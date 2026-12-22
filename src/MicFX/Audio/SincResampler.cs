using System.Numerics;
using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Streaming sample-rate converter: a Kaiser-windowed sinc (the design of
/// <see cref="RationalResampler"/>) in 256 phases with linear interpolation
/// between them, so the ratio is free and may change while it runs.
///
/// Measured: flat within 0.01 dB up to 0.41 times the lower of the two rates
/// (18 kHz for 44.1 kHz), images and aliases below -80 dB. The NAudio resampler
/// it replaces loses 3.5 dB at 12 kHz and 12 dB at 16 kHz with a 44.1 kHz
/// microphone, which makes a voice dull, and leaves images at -25 dB. Costs
/// about 0.15% of a core for a mono 44.1 kHz source.
///
/// Write input with <see cref="Write"/>, take output with <see cref="Read"/>.
/// Output frame 0 is input frame 0: there is no delay in the samples, but a
/// frame can only be computed when <see cref="LookaheadFrames"/> more have been
/// written. Allocates nothing after construction.
/// </summary>
public sealed class SincResampler
{
    private const int Phases = 256;
    private const int Taps = 64;            // at a cutoff set by the input rate; more when reducing the rate
    private const double Cutoff = 0.46;     // -6 dB point, relative to the lower rate
    private const double KaiserBeta = 7.86; // 80 dB

    private readonly int channels;
    private readonly int taps;
    private readonly double nominalStep;
    private readonly float[] kernel;     // [phase 0..Phases][tap]
    private readonly float[] row;        // the interpolated phase
    private readonly float[][] history;  // per channel
    private int filled;                  // frames in history
    private int dataEnd;                 // frames in history that are input, not the zeros of WriteEnd
    private int position;                // integer part of the next output's position in history
    private double fraction;
    private double step;

    /// <param name="maxWrite">Most frames a single <see cref="Write"/> may bring.</param>
    public SincResampler(int fromRate, int toRate, int channels, int maxWrite)
    {
        this.channels = channels;
        MaxWrite = maxWrite;
        nominalStep = step = (double)fromRate / toRate;
        double scale = Math.Min(1.0, (double)toRate / fromRate);
        taps = (int)Math.Ceiling(Taps / scale / 16) * 16; // whole vectors
        LookaheadFrames = taps / 2;
        kernel = BuildKernel(taps, Cutoff * scale);
        row = new float[taps];
        history = new float[channels][];
        for (int c = 0; c < channels; c++) history[c] = new float[2 * taps + 2 * maxWrite];
        Reset();
    }

    public int MaxWrite { get; }

    /// <summary>Input frames needed beyond the position of an output frame: the latency.</summary>
    public int LookaheadFrames { get; }

    /// <summary>
    /// Runs through the input faster (positive) or slower than the two rates
    /// say, by this share: 0.001 is 0.1%. May change at any time; the output stays
    /// continuous.
    /// </summary>
    public double RateAdjustment { set => step = nominalStep * (1 + value); }

    /// <summary>Forgets all input; the next frame written is the next one played.</summary>
    public void Reset()
    {
        foreach (var h in history) Array.Clear(h);
        filled = position = LookaheadFrames - 1; // zeros before the first frame
        dataEnd = int.MaxValue;
        fraction = 0;
    }

    private static float[] BuildKernel(int taps, double cutoff)
    {
        var kernel = new float[(Phases + 1) * taps];
        var one = new double[taps];
        int half = taps / 2;
        double i0Beta = BesselI0(KaiserBeta);
        for (int p = 0; p <= Phases; p++)
        {
            double sum = 0;
            for (int k = 0; k < taps; k++)
            {
                double t = k - (half - 1) - (double)p / Phases; // input frames from the output position
                double x = 2 * cutoff * t;
                double sinc = Math.Abs(x) < 1e-12 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                double r = t / half;
                one[k] = sinc * BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0Beta;
                sum += one[k];
            }
            // The same DC gain in every phase, so a constant stays a constant.
            for (int k = 0; k < taps; k++) kernel[p * taps + k] = (float)(one[k] / sum);
        }
        return kernel;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, q = x * x / 4;
        for (int k = 1; k < 50; k++)
        {
            term *= q / (k * k);
            sum += term;
            if (term < sum * 1e-12) break;
        }
        return sum;
    }

    /// <summary>How many more input frames must be written before <paramref name="outputFrames"/> can be read.</summary>
    public int FramesNeeded(int outputFrames)
    {
        if (outputFrames <= 0) return 0;
        double last = position + fraction + (outputFrames - 1) * step;
        // One spare: Read adds up the steps one by one and may round differently.
        return Math.Max(0, (int)last + LookaheadFrames + 2 - filled);
    }

    /// <summary>
    /// Appends interleaved input, at most <see cref="MaxWrite"/> frames. Samples
    /// that are not a number, or 60 dB over full scale, become silence: one NaN
    /// from a driver or a file would stay in every filter after this one.
    /// </summary>
    public void Write(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / channels;
        MakeRoom(frames);
        for (int c = 0; c < channels; c++)
        {
            var to = history[c].AsSpan(filled, frames);
            for (int i = 0; i < to.Length; i++)
            {
                float v = interleaved[i * channels + c];
                to[i] = MathF.Abs(v) < 1000f ? v : 0f; // false for NaN
            }
        }
        filled += frames;
    }

    /// <summary>
    /// Marks the end of the input: <see cref="Read"/> then plays to the last
    /// frame written and returns 0 from there on, until <see cref="Reset"/>.
    /// </summary>
    public void WriteEnd()
    {
        MakeRoom(LookaheadFrames + 1);
        dataEnd = filled;
        foreach (var h in history) Array.Clear(h, filled, LookaheadFrames + 1);
        filled += LookaheadFrames + 1;
    }

    private void MakeRoom(int frames)
    {
        if (filled + frames <= history[0].Length) return;
        int drop = position - (LookaheadFrames - 1); // older frames are not used any more
        if (filled - drop + frames > history[0].Length)
            throw new InvalidOperationException("Read the output before writing more input.");
        foreach (var h in history) Array.Copy(h, drop, h, 0, filled - drop);
        filled -= drop;
        position -= drop;
        if (dataEnd != int.MaxValue) dataEnd -= drop;
    }

    /// <summary>Produces interleaved output until the buffer is full or the input runs out. Returns frames.</summary>
    public int Read(Span<float> interleaved)
    {
        int frames = interleaved.Length / channels;
        int made = 0;
        for (; made < frames; made++)
        {
            if (position + LookaheadFrames >= filled || position + fraction > dataEnd - 1e-6) break;

            float phase = (float)(fraction * Phases);
            int p = Math.Min((int)phase, Phases - 1);
            var blend = new Vector<float>(phase - p);
            int a = p * taps, b = a + taps, x = position - (LookaheadFrames - 1);
            if (channels == 1)
            {
                var sum = Vector<float>.Zero;
                var h = history[0];
                for (int k = 0; k < taps; k += Vector<float>.Count)
                {
                    var low = new Vector<float>(kernel, a + k);
                    sum += new Vector<float>(h, x + k) * (low + blend * (new Vector<float>(kernel, b + k) - low));
                }
                interleaved[made] = Vector.Sum(sum);
            }
            else
            {
                for (int k = 0; k < taps; k += Vector<float>.Count)
                {
                    var low = new Vector<float>(kernel, a + k);
                    (low + blend * (new Vector<float>(kernel, b + k) - low)).CopyTo(row, k);
                }
                for (int c = 0; c < channels; c++)
                {
                    var sum = Vector<float>.Zero;
                    var h = history[c];
                    for (int k = 0; k < taps; k += Vector<float>.Count)
                        sum += new Vector<float>(h, x + k) * new Vector<float>(row, k);
                    interleaved[made * channels + c] = Vector.Sum(sum);
                }
            }

            fraction += step;
            int whole = (int)fraction;
            position += whole;
            fraction -= whole;
        }
        return made;
    }
}

/// <summary>
/// Converts a source to another sample rate. Ends when the source ends, after
/// playing it to its last sample. When the source delivers again after that (a
/// looping clip that was rewound), the next Read starts afresh with it.
/// </summary>
public sealed class SincResamplingSampleProvider : ISampleProvider
{
    private const int ChunkFrames = 1024;

    private readonly ISampleProvider source;
    private readonly SincResampler? resampler; // null when the rates are equal
    private readonly float[] input;
    private readonly int channels;
    private bool sourceEnded;
    private bool reportEnd;

    public WaveFormat WaveFormat { get; }

    public SincResamplingSampleProvider(ISampleProvider source, int targetRate)
    {
        this.source = source;
        channels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(targetRate, channels);
        if (source.WaveFormat.SampleRate != targetRate)
            resampler = new SincResampler(source.WaveFormat.SampleRate, targetRate, channels, ChunkFrames);
        input = new float[resampler == null ? 0 : ChunkFrames * channels];
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (resampler == null) return source.Read(buffer, offset, count);
        if (reportEnd)
        {
            reportEnd = false;
            return 0;
        }

        int done = 0;
        count -= count % channels;
        while (done < count)
        {
            done += resampler.Read(buffer.AsSpan(offset + done, count - done)) * channels;
            if (done == count) break;
            if (sourceEnded)
            {
                sourceEnded = false;
                resampler.Reset();
                reportEnd = done > 0; // a short read now, then a 0
                break;
            }
            int wanted = Math.Clamp(resampler.FramesNeeded((count - done) / channels), 1, ChunkFrames);
            int n = source.Read(input, 0, wanted * channels);
            if (n > 0)
            {
                resampler.Write(input.AsSpan(0, n));
            }
            else
            {
                resampler.WriteEnd();
                sourceEnded = true;
            }
        }
        return done;
    }
}
