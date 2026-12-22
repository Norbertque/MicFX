namespace MicFX.Audio;

/// <summary>
/// Decides, frame by frame, when not to believe DeepFilterNet3. The model is
/// the better judge of speech in noise, but it takes some voices for noise:
/// laughter (above all with the mouth closed) and screams.
///
/// With RNNoise running next to it there is a second opinion. Where RNNoise is
/// sure of a voice, that voice is about as loud as the talker, and
/// DeepFilterNet3 cuts it much further than RNNoise does, the output changes
/// over to RNNoise's for as long as that lasts. Measured on 6 talkers after 6 s
/// of their normal speech, voice frames cut by more than 9 dB:
/// <code>
///                       model alone   second opinion   without RNNoise
/// screams                       72%             1.3%              6.8%
/// laughter, open                20%             0.5%               16%
/// laughter, closed              18%             1.2%               16%
/// speech, fan at 10 dB         2.4%             2.4%              2.4%
/// </code>
///
/// Without RNNoise a plainer rule stands in: a sound about as loud as the
/// talker's normal voice for at least 120 ms is cut by 6 dB at most. That
/// helps screams but hardly laughter.
///
/// All levels are in dBFS before any gain, over the same frequency range.
/// </summary>
internal sealed class VoiceSafeguard
{
    // Second opinion.
    private const float SureProbability = 0.7f, ProbabilitySpan = 0.15f;
    private const float DisagreementDb = 6f, DisagreementSpanDb = 4f;
    private const float NearTalkerDb = 15f;

    // Without one.
    private const float LoudMarginDb = 5f, LoudShare = 0.5f;
    private const int LoudFrames = 12;

    private const float LevelSpanDb = 6f;

    private readonly float[] recentLevels = new float[LoudFrames];
    private int levelPos;
    private float mix;

    /// <summary>
    /// Level of the talker's voice, following the louder parts of clear
    /// speech; NaN before any was heard.
    /// </summary>
    public float TalkerLevelDb { get; private set; } = float.NaN;

    /// <summary>True when the last frame was clear speech that the model left alone.</summary>
    public bool ClearSpeech { get; private set; }

    /// <summary>How far the safeguard is active, 0..1.</summary>
    public float Active => mix;

    public VoiceSafeguard() => Reset();

    public void Reset()
    {
        Array.Fill(recentLevels, float.PositiveInfinity);
        levelPos = 0;
        mix = 0f;
        TalkerLevelDb = float.NaN;
        ClearSpeech = false;
    }

    /// <summary>First call for every frame: its level before and after the model, and the model's local SNR.</summary>
    public void Follow(float beforeDb, float afterDb, float snrDb)
    {
        recentLevels[levelPos] = beforeDb;
        levelPos = (levelPos + 1) % LoudFrames;
        ClearSpeech = snrDb > 10f && afterDb > beforeDb - 3f;
        if (!ClearSpeech) return;
        if (float.IsNaN(TalkerLevelDb)) TalkerLevelDb = beforeDb;
        TalkerLevelDb += (beforeDb - TalkerLevelDb) * (beforeDb > TalkerLevelDb ? 0.02f : 0.004f);
    }

    /// <summary>
    /// Whether <see cref="SecondOpinion"/> can come out above zero for this
    /// frame; if not, the other model's level need not be measured (pass -∞).
    /// </summary>
    public bool NeedsSecondOpinion(float probability) =>
        mix > 0f || (probability > SureProbability && !float.IsNaN(TalkerLevelDb));

    /// <summary>
    /// The share of the other model's output in this frame, 0..1, from this
    /// model's level, the other's and the other's speech probability.
    /// </summary>
    public float SecondOpinion(float afterDb, float otherDb, float probability)
    {
        float want = float.IsNaN(TalkerLevelDb)
            ? 0f
            : Ramp(probability - SureProbability, ProbabilitySpan)
                * Ramp(otherDb - afterDb - DisagreementDb, DisagreementSpanDb)
                * Ramp(otherDb - (TalkerLevelDb - NearTalkerDb), LevelSpanDb);
        return Approach(want, up: 0.6f, down: 0.15f);
    }

    /// <summary>The share of the untreated signal in this frame when there is no second opinion, 0..0.5.</summary>
    public float KeepLoudVoice(float beforeDb, float afterDb)
    {
        float want = 0f;
        if (!float.IsNaN(TalkerLevelDb))
        {
            float steady = float.PositiveInfinity;
            foreach (float level in recentLevels) steady = MathF.Min(steady, level);
            want = Ramp(steady - (TalkerLevelDb - LoudMarginDb), LevelSpanDb) * Ramp(beforeDb - afterDb - 6f, 6f);
        }
        return LoudShare * Approach(want, up: 0.5f, down: 0.2f);
    }

    private static float Ramp(float x, float span) => Math.Clamp(x / span, 0f, 1f);

    private float Approach(float want, float up, float down)
    {
        mix += (want - mix) * (want > mix ? up : down);
        if (want == 0f && mix < 1e-3f) mix = 0f;
        return mix;
    }
}
