namespace MicFX.Audio;

/// <summary>
/// Silences the signal between phrases using a speech score per 10 ms frame
/// (from the noise suppression model), rather than signal level. A level gate
/// opens for anything loud — desk knocks, keyboard hits — while this one opens
/// only for speech.
///
/// Opens quickly when the score reaches <see cref="OpenThreshold"/>. Once open
/// it only takes <see cref="CloseThreshold"/> to stay open: the end of a word
/// scores lower than its beginning, and the higher opening threshold is what
/// keeps noise out. It stays open for a hold period after the last speech frame
/// so pauses between words don't chop, then fades out. Gain changes are linear
/// ramps per sample, so there are no clicks.
///
/// The audio the gate is applied to is the model's output, which lags the
/// input the score was computed from. The gate is therefore already opening
/// when a word onset arrives.
/// </summary>
public sealed class VoiceGate
{
    private readonly int channels;
    private readonly int holdFrames;
    private readonly float attackStep;
    private readonly float releaseStep;
    private int holdLeft;
    private float gain;

    /// <summary>Score that opens the gate.</summary>
    public float OpenThreshold { get; }

    /// <summary>Score that keeps it open.</summary>
    public float CloseThreshold { get; }

    /// <summary>Current gain, 0 (closed) to 1 (open).</summary>
    public float Gain => gain;

    public VoiceGate(int sampleRate, int channels, float openThreshold, float closeThreshold,
        int holdMs = 200, float attackMs = 5f, float releaseMs = 80f, int frameMs = 10)
    {
        if (closeThreshold > openThreshold)
            throw new ArgumentException("The gate would close at a score that opens it.", nameof(closeThreshold));
        this.channels = channels;
        OpenThreshold = openThreshold;
        CloseThreshold = closeThreshold;
        holdFrames = Math.Max(0, holdMs / frameMs);
        attackStep = 1f / Math.Max(1f, attackMs * sampleRate / 1000f);
        releaseStep = 1f / Math.Max(1f, releaseMs * sampleRate / 1000f);
    }

    /// <summary>Forgets the hold and closes the gate, or opens it when it starts out bypassed.</summary>
    public void Reset(bool open = false)
    {
        holdLeft = 0;
        gain = open ? 1f : 0f;
    }

    /// <summary>
    /// Applies the gate to one interleaved frame given that frame's speech
    /// score. Bypassed, it opens and stays open but keeps listening, so it can
    /// be switched on and off without a click or a lost word.
    /// </summary>
    public void ProcessFrame(float[] buffer, int offset, int frames, float speechScore, bool bypass = false)
    {
        if (speechScore >= (holdLeft > 0 ? CloseThreshold : OpenThreshold)) holdLeft = holdFrames + 1;
        else if (holdLeft > 0) holdLeft--;
        float target = holdLeft > 0 || bypass ? 1f : 0f;
        if (gain == 1f && target == 1f) return;

        for (int f = 0; f < frames; f++)
        {
            if (gain < target) gain = MathF.Min(target, gain + attackStep);
            else if (gain > target) gain = MathF.Max(target, gain - releaseStep);

            int i = offset + f * channels;
            for (int ch = 0; ch < channels; ch++)
                buffer[i + ch] *= gain;
        }
    }
}
