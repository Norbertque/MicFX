using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Turns the output down when it would be too loud for the people listening.
///
/// The peak limiter after it cannot do that: it only keeps single peaks under
/// full scale, and a levelled voice at double volume stays under it while being
/// several times louder than everyone else in the call. This one measures
/// loudness the way the ear judges it (K-weighted, ITU-R BS.1770) over the last
/// 400 ms and holds it at <see cref="LimitLufs"/>. A second window of 100 ms,
/// which may be 3 dB louder, catches a shout sooner. The first tenth of a second
/// of a shout still gets through louder: seeing it coming would take a delay.
///
/// The limit comes from recorded speech of 6 people. With the mic at 100% and
/// the leveler at its maximum, their loudest 400 ms reach -11.0 LUFS from a mic
/// that is itself loud (speech comes in at -20 LUFS) and less from others, so
/// normal speech is left alone. Shouting reaches -4, and up to +2 with the
/// leveler off.
///
/// It adds no delay. While nothing is too loud, the gain is exactly 1 and the
/// audio passes through bit-exact.
/// </summary>
public class LoudnessGuardSampleProvider : ISampleProvider
{
    /// <summary>The loudest that any 400 ms may be.</summary>
    public const double LimitLufs = -10.5;

    private const double ShortLimitLufs = LimitLufs + 3.0;
    private const double RecoveryDbPerSecond = 4.0;
    private const double MaxReductionDb = 30.0; // sound that is louder still is broken, and must not mute what follows for long

    private const int BlockFrames = LoudnessMeter.SampleRate / 100; // 10 ms: one gain step
    private const int Blocks = 40;                                  // 400 ms
    private const int ShortBlocks = 10;                             // 100 ms
    private const double SilentPower = 1e-20;

    private readonly ISampleProvider source;
    private readonly KWeighting weighting = new();
    private readonly double[] powers = new double[Blocks]; // of the last 40 blocks
    private int blockPos;
    private int blockFill;
    private double blockPower;

    private double reductionDb;
    private double maxExcessDb;
    private float gain = 1f, gainStep, targetGain = 1f;

    public WaveFormat WaveFormat => source.WaveFormat;

    /// <param name="source">Stereo at 48 kHz.</param>
    public LoudnessGuardSampleProvider(ISampleProvider source)
    {
        if (source.WaveFormat.Channels != 2 || source.WaveFormat.SampleRate != LoudnessMeter.SampleRate)
            throw new ArgumentException("The loudness guard works on 48 kHz stereo.", nameof(source));
        this.source = source;
    }

    /// <summary>
    /// How far the sound was over the limit at most since the previous call, in
    /// dB; 0 when it was not. Call it from the audio thread, e.g. a meter
    /// callback in the same chain.
    /// </summary>
    public float ConsumeMaxExcessDb()
    {
        double excess = maxExcessDb;
        maxExcessDb = 0;
        return (float)excess;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        for (int i = offset; i + 1 < offset + read; i += 2)
        {
            blockPower += weighting.Power(buffer[i], buffer[i + 1]);
            if (gain != 1f || gainStep != 0f)
            {
                gain += gainStep;
                buffer[i] *= gain;
                buffer[i + 1] *= gain;
            }
            if (++blockFill == BlockFrames) EndBlock();
        }
        return read;
    }

    /// <summary>Measures the last windows and sets where the gain goes during the next block.</summary>
    private void EndBlock()
    {
        // One broken sample from a stage before would stay in the filters and mute the output for good.
        if (!double.IsFinite(blockPower)) blockPower = 0;
        // Silence would leave numbers in there that are too small to calculate with quickly.
        if (blockPower < SilentPower) weighting.Reset();
        powers[blockPos] = blockPower;
        blockPos = (blockPos + 1) % Blocks;
        blockPower = 0;
        blockFill = 0;

        double all = 0, recent = 0;
        for (int age = 1; age <= Blocks; age++)
        {
            all += powers[(blockPos + Blocks - age) % Blocks];
            if (age == ShortBlocks) recent = all;
        }
        double excess = Math.Max(
            LoudnessMeter.Lufs(all / (Blocks * BlockFrames)) - LimitLufs,
            LoudnessMeter.Lufs(recent / (ShortBlocks * BlockFrames)) - ShortLimitLufs);
        maxExcessDb = Math.Max(maxExcessDb, excess);

        const double recovery = RecoveryDbPerSecond * BlockFrames / LoudnessMeter.SampleRate;
        reductionDb = Math.Max(Math.Clamp(excess, 0, MaxReductionDb), reductionDb - recovery);

        gain = targetGain; // the steps may have missed it by a rounding error
        targetGain = reductionDb == 0 ? 1f : (float)Math.Pow(10, -reductionDb / 20);
        gainStep = (targetGain - gain) / BlockFrames;
    }
}
