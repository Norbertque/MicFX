using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Voice leveler: downward compressor with automatic make-up gain, driven by a
/// single 0-100 "amount" (higher = tighter, louder).
///
/// It looks ahead 5 ms: the gain follows the loudest sample of a 10 ms window
/// whose newest half has not been played yet, so the gain is already down when
/// a phrase starts. Up to 1.13.0 the first milliseconds of every phrase got the
/// full make-up gain, and whatever then went over 0.95 was folded back by a
/// tanh that turned 0.951 into 0.740, which crackled on loud vowels. There is
/// no clipping here any more; the limiter after the mixer catches what is left.
///
/// Make-up gain is for the voice, not for the silence between words: in a pause
/// (below about -50 dBFS) the reduction stays where the last word left it and
/// the make-up fades out. Otherwise, at 100, it lifts pauses by up to 13.75 dB,
/// which undoes most of the noise suppression before it and makes the leftover
/// noise pump up between words.
///
/// The gain is computed every 16 samples (0.33 ms) and interpolated, which
/// costs 0.04% of a core (was 0.09%).
/// </summary>
public class CompressorSampleProvider : ISampleProvider
{
    /// <summary>How far the audio is delayed while the leveler is on.</summary>
    public const float LookaheadMs = 5f;

    private const float WindowMs = 10f;
    private const float AttackMs = 1.5f;
    private const float ReleaseMs = 250f;
    private const float KneeDb = 6f;
    private const float AmountGlideMs = 20f;
    private const float SwitchMs = 10f; // crossfade when switched on or off

    // The threshold formula was tuned against the envelope of 1.13.0 (5 ms up,
    // 90 ms down, following every sample), which sat about 9.3 dB below the peaks
    // of a voice. With this difference taken off, recorded speech of 8 people is
    // as loud as before: the mean moved by less than 0.2 dB at any amount.
    private const float PeakToEnvelopeDb = 9.3f;

    // Peak levels between which the make-up gain fades out, and below which the
    // reduction is held. The peaks of steady noise are 10 dB above its RMS, so
    // this is the same fade as before for noise (-52 to -65 dBFS RMS): at amount
    // 100, noise at -62 dBFS RMS is lifted by 4.2 dB (was 4.9), not by 13.75.
    private const float MakeupFullDb = -42f;
    private const float MakeupNoneDb = -55f;
    private const float MakeupFadeMs = 120f;
    private const float PauseDb = -42f;

    private const int ControlFrames = 16;

    private readonly ISampleProvider source;
    private readonly int channels;
    private readonly float attack, release, fade, glide; // share of the distance covered per control step
    private readonly float switchStep;
    private readonly float[] delay;       // interleaved, lookahead frames
    private readonly float[] blockPeaks;  // peak of the last control blocks, spanning the window
    private readonly int lookahead;       // frames

    private int delayPos;                 // frames
    private int peakPos;
    private int blockFill;
    private float blockPeak;

    private float shapedAmount;           // the amount in effect, gliding to the one set
    private float reductionDb;
    private float makeupDb;
    private float gain = 1f, gainStep;

    private bool active;                  // delay line and detector are running
    private int warmup;                   // frames until the delay line holds only fresh audio
    private float wet;                    // 0 = untouched input, 1 = delayed and levelled
    private volatile float amount = 0.5f;

    public bool Enabled { get; set; }
    public WaveFormat WaveFormat => source.WaveFormat;

    /// <summary>Delay while enabled, in samples per channel.</summary>
    public int LatencySamples => lookahead;

    public CompressorSampleProvider(ISampleProvider source)
    {
        this.source = source;
        channels = source.WaveFormat.Channels;
        float rate = source.WaveFormat.SampleRate;
        lookahead = (int)(LookaheadMs * rate / 1000f);
        delay = new float[lookahead * channels];
        blockPeaks = new float[(int)MathF.Ceiling(WindowMs * rate / 1000f / ControlFrames)];
        attack = Share(AttackMs, rate);
        release = Share(ReleaseMs, rate);
        fade = Share(MakeupFadeMs, rate);
        glide = Share(AmountGlideMs, rate);
        switchStep = 1f / (SwitchMs * rate / 1000f);
    }

    private static float Share(float ms, float rate) => 1f - MathF.Exp(-ControlFrames / (ms * rate / 1000f));

    /// <summary>0–100: scales threshold, ratio and make-up together.</summary>
    public void SetAmount(float amount) => this.amount = Math.Clamp(amount, 0f, 100f) / 100f;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        if (Enabled && !active) Start();
        if (!active) return read;

        int frames = read / channels;
        int at = offset;
        while (frames > 0)
        {
            int n = Math.Min(frames, Math.Min(ControlFrames - blockFill, lookahead - delayPos));
            if (warmup > 0) n = Math.Min(n, warmup);
            Process(buffer.AsSpan(at, n * channels));
            at += n * channels;
            frames -= n;
        }
        return read;
    }

    private void Start()
    {
        active = true;
        warmup = lookahead;
        wet = 0f;
        Array.Clear(blockPeaks);
        blockPeak = 0f;
        blockFill = 0;
        reductionDb = makeupDb = 0f;
        gain = 1f;
        gainStep = 0f;
        shapedAmount = amount;
    }

    /// <summary>One run inside a control block and without a wrap of the delay line.</summary>
    private void Process(Span<float> x)
    {
        var line = delay.AsSpan(delayPos * channels, x.Length);
        float peak = blockPeak;
        foreach (float v in x) peak = MathF.Max(peak, MathF.Abs(v));
        blockPeak = peak;

        int n = x.Length / channels;
        if (warmup > 0)
        {
            x.CopyTo(line); // the input goes out untouched until the line is filled
            gain += gainStep * n;
            warmup -= n;
        }
        else if (wet >= 1f && Enabled)
        {
            float g = gain;
            for (int i = 0; i < x.Length; i += channels)
            {
                g += gainStep;
                for (int c = i; c < i + channels; c++)
                {
                    float delayed = line[c];
                    line[c] = x[c];
                    x[c] = delayed * g;
                }
            }
            gain = g;
        }
        else
        {
            float step = Enabled ? switchStep : -switchStep;
            for (int i = 0; i < x.Length; i += channels)
            {
                gain += gainStep;
                wet = Math.Clamp(wet + step, 0f, 1f);
                for (int c = i; c < i + channels; c++)
                {
                    float delayed = line[c];
                    line[c] = x[c];
                    x[c] += wet * (delayed * gain - x[c]);
                }
            }
            if (wet == 0f && !Enabled) active = false;
        }

        delayPos += n;
        if (delayPos == lookahead) delayPos = 0;
        blockFill += n;
        if (blockFill == ControlFrames) UpdateGain();
    }

    private void UpdateGain()
    {
        blockPeaks[peakPos] = blockPeak;
        if (++peakPos == blockPeaks.Length) peakPos = 0;
        blockPeak = 0f;
        blockFill = 0;

        float max = 1e-6f;
        foreach (float p in blockPeaks) max = MathF.Max(max, p);
        if (!float.IsFinite(max)) max = 1e-6f; // one bad sample must not stick in the gain for good
        float peakDb = 20f * MathF.Log10(max);

        shapedAmount += (amount - shapedAmount) * glide;
        float thresholdDb = -12f - 18f * shapedAmount;
        float slope = 1f - 1f / (2f + 4f * shapedAmount);
        float fullMakeupDb = -thresholdDb * slope * 0.55f;

        float over = peakDb - PeakToEnvelopeDb - thresholdDb;
        float knee = Math.Clamp(over + KneeDb / 2f, 0f, KneeDb);
        float reduction = slope * (knee * knee / (2f * KneeDb) + MathF.Max(over - KneeDb / 2f, 0f));
        if (reduction > reductionDb) reductionDb += (reduction - reductionDb) * attack;
        else if (peakDb > PauseDb) reductionDb += (reduction - reductionDb) * release;

        float makeup = fullMakeupDb * Math.Clamp((peakDb - MakeupNoneDb) / (MakeupFullDb - MakeupNoneDb), 0f, 1f);
        makeupDb += (makeup - makeupDb) * (makeup > makeupDb ? attack : fade);
        if (makeupDb < 1e-3f) makeupDb = 0f;

        float next = MathF.Exp((makeupDb - reductionDb) * (MathF.Log(10f) / 20f));
        gainStep = (next - gain) / ControlFrames;
    }
}
