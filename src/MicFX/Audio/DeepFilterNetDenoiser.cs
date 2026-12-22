using System.Runtime.CompilerServices;

namespace MicFX.Audio;

/// <summary>
/// DeepFilterNet3 for a live microphone, with RNNoise as a second opinion on
/// what is a voice (see <see cref="VoiceSafeguard"/>; without its library a
/// plainer safeguard takes over).
///
/// The model expects speech at a usual recording level and mutes anything
/// quieter than about -50 dBFS, which is where some microphones put a normal
/// voice. This class brings the voice to about -26 dBFS first and takes
/// exactly that gain back out of the result, sample by sample, so only the
/// model notices. Measured on 8 talkers with fan noise 25 dB below: from -70
/// to -14 dBFS the voice changes by 0.2 to 0.3 dB; without the gain it is
/// gone at -55 (-27 dB) and below.
///
/// The gain does not have to be exact, the model works well from -44 to about
/// 0 dBFS, so it can move slowly and never needs to react to noise:
/// <list type="bullet">
/// <item>It follows <see cref="DeepFilterNet.TalkerLevelDb"/>, which only
/// moves during clear speech.</item>
/// <item>Before the talker is known, and again after 3 s without clear
/// speech, it goes by the loudest recent sound instead.</item>
/// </list>
/// It must be about right from the first frame on, though: what the model
/// hears first shapes how it treats the voice for many seconds. So the first
/// 50 ms of sound set the gain at once. With a fixed start at +18 dB, a voice
/// at -26 dBFS over a loud fan (10 dB below) had 4.4% of its frames cut by
/// more than 9 dB; now it is 2.4%, against 2.1% with the ideal gain.
/// </summary>
public sealed class DeepFilterNetDenoiser : IFrameDenoiser
{
    private const int FrameSize = DeepFilterNet.FrameSize;

    // For TalkerLevelDb, which follows the louder parts: 3 dB above the average level of the speech.
    private const float VoiceTargetDb = -23f;
    private const float MinGainDb = -12f, MaxGainDb = 36f;
    // 10 dB/s up, 30 dB/s down. Not critical: ten times faster measured the same.
    private const float RisePerFrameDb = 0.1f, FallPerFrameDb = 0.3f;

    // While the talker's level is unknown (or may have changed).
    private const float MaxUnknownGainDb = 24f;
    // 10 dB below the target for the talker, because it may be noise: at -30 dBFS more of it
    // stays, at -36 a quiet voice starts to suffer.
    private const float LoudestTargetDb = -33f;
    private const float LoudestDecayPerFrameDb = 0.05f;   // 5 dB/s
    // A knock when the mic is switched on must not keep the gain down for the first words. So
    // for the first 2 s of sound it is forgotten at 60 dB/s, and the gain rises as fast. Not for
    // longer: the gain would go up between key strokes and make them pass for speech.
    private const float FirstRisePerFrameDb = 0.6f;
    private const int SettlingFrames = 200;
    private const float DigitalSilenceDb = -100f;
    private const int FramesWithoutSpeech = 300;
    private const int FirstFrames = 5;

    private static readonly Lazy<string?> loadError = new(() =>
    {
        try
        {
            _ = DeepFilterNetWeights.Shared;
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    });

    /// <summary>True when the weights are in this build and intact. Loads them on first use.</summary>
    public static bool IsAvailable => loadError.Value == null;

    /// <summary>Why the model cannot be used, when IsAvailable is false.</summary>
    public static string? UnavailableReason => loadError.Value;

    private readonly DeepFilterNet model = new() { KeepVoice = true };
    private readonly RnNoiseDenoiser? secondOpinion;
    private readonly float[] scaled = new float[FrameSize];
    private readonly float[] opinion = new float[FrameSize];

    // Gain at the end of each of the last frames, newest first. The output is
    // three frames behind, so its gain ramps from the last entry to the one before.
    private readonly float[] gains = new float[DeepFilterNet.DelaySamples / FrameSize + 2];
    private float gainDb;
    private float loudestDb;
    private int framesWithoutSpeech;
    private int framesHeard;   // up to SettlingFrames, digital silence does not count

    public int DelaySamples => DeepFilterNet.DelaySamples;

    /// <summary>The gain in front of the model at the end of the last frame.</summary>
    internal float GainDb => gainDb;

    internal DeepFilterNet Model => model;

    public DeepFilterNetDenoiser() : this(useRnNoise: true)
    {
    }

    internal DeepFilterNetDenoiser(bool useRnNoise)
    {
        if (useRnNoise && RnNoiseDenoiser.IsAvailable) secondOpinion = new RnNoiseDenoiser();
        Reset();
    }

    public void Reset()
    {
        model.Reset();
        secondOpinion?.Reset();
        gainDb = 0f;
        loudestDb = DigitalSilenceDb;
        framesWithoutSpeech = 0;
        framesHeard = 0;
        Array.Fill(gains, ToLinear(gainDb));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (framesHeard < FirstFrames) StartWith(input);
        else gainDb = Math.Clamp(WantedGainDb(), gainDb - FallPerFrameDb, gainDb + (Settling ? FirstRisePerFrameDb : RisePerFrameDb));
        gains.AsSpan(0, gains.Length - 1).CopyTo(gains.AsSpan(1));
        gains[0] = ToLinear(gainDb);

        float from = gains[1], step = (gains[0] - from) / FrameSize;
        for (int i = 0; i < FrameSize; i++) scaled[i] = input[i] * (from + step * (i + 1));
        float probability = 1f;
        if (secondOpinion == null)
        {
            model.Process(scaled, scaled, gainDb);
        }
        else
        {
            probability = secondOpinion.Process(scaled, opinion);
            model.Process(scaled, scaled, gainDb, opinion, probability);
        }
        from = gains[^1];
        step = (gains[^2] - from) / FrameSize;
        for (int i = 0; i < FrameSize; i++) output[i] = scaled[i] / (from + step * (i + 1));

        return SpeechScore(model.LocalSnrDb, model.SafeguardMix, probability);
    }

    /// <summary>
    /// For the voice gate: the local SNR of -15..35 dB as 0..1. What the
    /// safeguard keeps counts as voice, or the gate would mute it after all, but
    /// only from its second frame on, because a key stroke can fool RNNoise for
    /// one. And RNNoise has to agree: clicks that have a high SNR for
    /// DeepFilterNet3 are often none for RNNoise, and the other way around.
    /// </summary>
    internal static float SpeechScore(float snrDb, float safeguard, float rnNoiseProbability) =>
        MathF.Min(Math.Clamp(MathF.Max((snrDb + 15f) / 50f, 2f * safeguard - 1f), 0f, 1f), rnNoiseProbability);

    /// <summary>Sets the gain at once by the first sound after a reset.</summary>
    private void StartWith(ReadOnlySpan<float> input)
    {
        float power = 0f;
        for (int i = 0; i < FrameSize; i++) power += input[i] * input[i];
        float level = 10f * MathF.Log10(power / FrameSize + 1e-20f);
        if (!(level > DigitalSilenceDb && level < 60f)) return;   // what a broken driver sends is no sound

        loudestDb = MathF.Max(level, loudestDb);
        gainDb = GainForLoudest();
        if (framesHeard++ == 0) Array.Fill(gains, ToLinear(gainDb));   // only silence came before
    }

    private bool Settling => framesHeard < SettlingFrames && float.IsNaN(model.TalkerLevelDb);

    private float WantedGainDb()
    {
        framesWithoutSpeech = model.ClearSpeech ? 0 : Math.Min(framesWithoutSpeech + 1, FramesWithoutSpeech);
        float level = model.InputLevelDb, talker = model.TalkerLevelDb;
        if (level > DigitalSilenceDb)
        {
            loudestDb = MathF.Max(level, loudestDb - (Settling ? FirstRisePerFrameDb : LoudestDecayPerFrameDb));
            if (framesHeard < SettlingFrames) framesHeard++;
        }

        if (float.IsNaN(talker)) return GainForLoudest();
        float want = Math.Clamp(VoiceTargetDb - talker, MinGainDb, MaxGainDb);
        return framesWithoutSpeech < FramesWithoutSpeech ? want : MathF.Max(want, GainForLoudest());
    }

    private float GainForLoudest() => Math.Clamp(LoudestTargetDb - loudestDb, MinGainDb, MaxUnknownGainDb);

    private static float ToLinear(float db) => MathF.Pow(10f, db / 20f);

    public void Dispose() => secondOpinion?.Dispose();
}
