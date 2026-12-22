using System.Runtime.CompilerServices;

namespace MicFX.Audio;

/// <summary>
/// DeepFilterNet3 for a live microphone.
///
/// The model expects speech at a usual recording level and mutes anything
/// quieter than about -50 dBFS, which is where some microphones put a normal
/// voice. This class brings the voice to about -26 dBFS first and takes
/// exactly that gain back out of the result, sample by sample, so only the
/// model notices. Measured on 8 talkers with fan noise 25 dB below: from -70
/// to -14 dBFS the voice changes by 0.2 to 0.4 dB; without the gain it is
/// gone at -55 (-27 dB) and below.
///
/// The gain does not have to be exact, the model works well from -44 to about
/// 0 dBFS, so it can move slowly and never needs to react to noise:
/// <list type="bullet">
/// <item>It follows <see cref="DeepFilterNet.TalkerLevelDb"/>, which only
/// moves during clear speech.</item>
/// <item>Before the talker is known, and again after 3 s without clear
/// speech, it goes by the loudest recent sound instead. It starts at +18 dB,
/// which puts any voice between -62 and -18 dBFS in range from the first word.</item>
/// </list>
/// </summary>
public sealed class DeepFilterNetDenoiser : IFrameDenoiser
{
    private const int FrameSize = DeepFilterNet.FrameSize;

    private const float VoiceTargetDb = -26f;
    private const float MinGainDb = -12f, MaxGainDb = 36f;
    // 10 dB/s up, 30 dB/s down: a voice that is too loud for the model suffers sooner than one that is too quiet.
    private const float RisePerFrameDb = 0.1f, FallPerFrameDb = 0.3f;

    // While the talker's level is unknown (or may have changed).
    private const float StartGainDb = 18f, MaxUnknownGainDb = 24f;
    private const float LoudestTargetDb = -36f;
    private const float LoudestDecayPerFrameDb = 0.05f;   // 5 dB/s
    private const float DigitalSilenceDb = -100f;
    private const int FramesWithoutSpeech = 300;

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

    private readonly DeepFilterNet model = new() { KeepLoudVoice = true };
    private readonly float[] scaled = new float[FrameSize];

    // Gain at the end of each of the last frames, newest first. The output is
    // three frames behind, so its gain ramps from the last entry to the one before.
    private readonly float[] gains = new float[DeepFilterNet.DelaySamples / FrameSize + 2];
    private float gainDb;
    private float loudestDb;
    private int framesWithoutSpeech;

    public int DelaySamples => DeepFilterNet.DelaySamples;

    /// <summary>The gain in front of the model at the end of the last frame.</summary>
    internal float GainDb => gainDb;

    internal DeepFilterNet Model => model;

    public DeepFilterNetDenoiser() => Reset();

    public void Reset()
    {
        model.Reset();
        gainDb = StartGainDb;
        loudestDb = LoudestTargetDb - StartGainDb;
        framesWithoutSpeech = 0;
        Array.Fill(gains, ToLinear(gainDb));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float Process(ReadOnlySpan<float> input, Span<float> output)
    {
        gainDb = Math.Clamp(WantedGainDb(), gainDb - FallPerFrameDb, gainDb + RisePerFrameDb);
        gains.AsSpan(0, gains.Length - 1).CopyTo(gains.AsSpan(1));
        gains[0] = ToLinear(gainDb);

        float from = gains[1], step = (gains[0] - from) / FrameSize;
        for (int i = 0; i < FrameSize; i++) scaled[i] = input[i] * (from + step * (i + 1));
        model.Process(scaled, scaled, gainDb);
        from = gains[^1];
        step = (gains[^2] - from) / FrameSize;
        for (int i = 0; i < FrameSize; i++) output[i] = scaled[i] / (from + step * (i + 1));

        // -15..35 dB to 0..1. What the safeguard keeps counts as voice, or a voice gate would mute it after all.
        return MathF.Max(Math.Clamp((model.LocalSnrDb + 15f) / 50f, 0f, 1f), model.LoudVoice);
    }

    private float WantedGainDb()
    {
        framesWithoutSpeech = model.ClearSpeech ? 0 : Math.Min(framesWithoutSpeech + 1, FramesWithoutSpeech);
        float level = model.InputLevelDb, talker = model.TalkerLevelDb;
        if (level > DigitalSilenceDb) loudestDb = MathF.Max(level, loudestDb - LoudestDecayPerFrameDb);

        float want = float.IsNaN(talker) ? MinGainDb : VoiceTargetDb - talker;
        if (float.IsNaN(talker) || framesWithoutSpeech == FramesWithoutSpeech)
            want = MathF.Max(want, Math.Clamp(LoudestTargetDb - loudestDb, 0f, MaxUnknownGainDb));
        return Math.Clamp(want, MinGainDb, MaxGainDb);
    }

    private static float ToLinear(float db) => MathF.Pow(10f, db / 20f);

    public void Dispose()
    {
    }
}
