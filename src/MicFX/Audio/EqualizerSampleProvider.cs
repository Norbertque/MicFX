using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Graphic equalizer with a configurable band count (10–20), log-spaced from
/// 31 Hz to 16 kHz, built from peaking biquads whose Q tracks the band spacing.
///
/// Changes are smooth: a slider sets a target that the band's gain approaches
/// over 20 ms with its filter state kept, and a new band layout is crossfaded in
/// over 20 ms. (Up to 1.13.0 every slider step put in a new filter with empty
/// state, which clicked.) The audio thread takes no locks and allocates nothing.
///
/// Bands at 0 dB cost nothing, each of the others 0.024% of a core. They run one
/// after the other over the whole block. A tail is cut at -300 dB: the float
/// state of 1.13.0 stayed denormal in silence for good, which many processors
/// compute far more slowly.
/// </summary>
public class EqualizerSampleProvider : ISampleProvider
{
    public const int MinBands = 10;
    public const int MaxBands = 20;

    private const float GlideMs = 20f;
    private const int RunFrames = 32;     // coefficients and tails are looked after this often
    private const int ChunkFrames = 512;  // while crossfading between two layouts

    private readonly ISampleProvider source;
    private readonly int channels;
    private readonly int sampleRate;
    private readonly int glideRuns;
    private readonly int fadeFrames;
    private readonly float[] outgoing;    // the old layout's output during a crossfade

    private Band[] latest;                // the layout SetGain works on; UI thread only
    private Band[]? pending;              // handed from the UI to the audio thread
    private Band[] current;               // audio thread only, like the rest
    private Band[]? incoming;
    private int faded;

    public WaveFormat WaveFormat => source.WaveFormat;

    public EqualizerSampleProvider(ISampleProvider source, int bandCount, float[]? gains = null)
    {
        this.source = source;
        channels = source.WaveFormat.Channels;
        sampleRate = source.WaveFormat.SampleRate;
        glideRuns = Math.Max(1, (int)(GlideMs * sampleRate / 1000f / RunFrames));
        fadeFrames = (int)(GlideMs * sampleRate / 1000f);
        outgoing = new float[ChunkFrames * channels];
        latest = current = Build(bandCount, gains);
    }

    /// <summary>Log-spaced centres, 31.25 Hz … 16 kHz (the classic octave bands when count = 10).</summary>
    public static float[] BuildFrequencies(int count)
    {
        count = Math.Clamp(count, MinBands, MaxBands);
        var freqs = new float[count];
        for (int i = 0; i < count; i++)
            freqs[i] = 31.25f * MathF.Pow(512f, i / (float)(count - 1));
        return freqs;
    }

    /// <summary>Re-maps a gain curve onto another number of bands (linear in log-frequency).</summary>
    public static float[] MapGains(float[] gains, int count)
    {
        var from = BuildFrequencies(gains.Length);
        var to = BuildFrequencies(count);
        if (from.Length == to.Length) return gains;

        var result = new float[to.Length];
        int last = Math.Min(gains.Length, from.Length) - 1;
        if (last < 0) return result;
        for (int i = 0; i < to.Length; i++)
        {
            double f = Math.Log(to[i]);
            if (f <= Math.Log(from[0])) { result[i] = gains[0]; continue; }
            if (f >= Math.Log(from[last])) { result[i] = gains[last]; continue; }
            int j = 1;
            while (j < last && Math.Log(from[j]) < f) j++;
            double f0 = Math.Log(from[j - 1]), f1 = Math.Log(from[j]);
            double t = (f - f0) / (f1 - f0);
            result[i] = (float)(gains[j - 1] * (1 - t) + gains[j] * t);
        }
        return result;
    }

    private Band[] Build(int count, float[]? gains)
    {
        var freqs = BuildFrequencies(count);
        float bandOctaves = 9f / (freqs.Length - 1);
        float ratio = MathF.Pow(2f, bandOctaves);
        float q = MathF.Sqrt(ratio) / (ratio - 1f);

        var bands = new Band[freqs.Length];
        for (int b = 0; b < bands.Length; b++)
            bands[b] = new Band(sampleRate, freqs[b], q, gains != null && b < gains.Length ? ClampGain(gains[b]) : 0f, channels, glideRuns);
        return bands;
    }

    private static float ClampGain(float db) => Math.Clamp(db, -15f, 15f);

    /// <summary>Change the number of bands (and optionally seed gains) while running. UI thread.</summary>
    public void SetBands(int count, float[]? gains)
    {
        latest = Build(count, gains);
        Interlocked.Exchange(ref pending, latest);
    }

    /// <summary>Set one band's gain in dB while running. UI thread.</summary>
    public void SetGain(int band, float db)
    {
        var bands = latest;
        if (band < 0 || band >= bands.Length) return;
        bands[band].TargetDb = ClampGain(db);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        var rest = buffer.AsSpan(offset, read - read % channels);
        while (rest.Length > 0)
        {
            incoming ??= Interlocked.Exchange(ref pending, null);
            if (incoming == null)
            {
                foreach (var band in current) band.Process(rest);
                break;
            }
            int n = Math.Min(rest.Length, Math.Min(outgoing.Length, (fadeFrames - faded) * channels));
            Crossfade(rest[..n], incoming);
            rest = rest[n..];
        }
        return read;
    }

    /// <summary>
    /// The new layout starts with empty filters, which takes the first
    /// milliseconds of the fade to pass while it is still inaudible.
    /// </summary>
    private void Crossfade(Span<float> x, Band[] next)
    {
        var old = outgoing.AsSpan(0, x.Length);
        x.CopyTo(old);
        foreach (var band in current) band.Process(old);
        foreach (var band in next) band.Process(x);
        for (int i = 0; i < x.Length; i += channels, faded++)
        {
            float t = (faded + 0.5f) / fadeFrames;
            float share = t * t * (3f - 2f * t);
            for (int c = i; c < i + channels; c++) x[c] = old[c] + (x[c] - old[c]) * share;
        }
        if (faded < fadeFrames) return;
        current = next;
        incoming = null;
        faded = 0;
    }

    /// <summary>
    /// One peaking filter (RBJ cookbook, the same as NAudio's PeakingEQ) in
    /// transposed direct form II with double state, for all channels.
    /// </summary>
    private sealed class Band
    {
        private const double Inaudible = 1e-7;  // state below which a band back at 0 dB is dropped, -140 dB
        private const double Silent = 1e-15;    // state below which a tail is cut, far above denormal numbers

        private readonly double cos, alpha;
        private readonly double[] s1, s2; // per channel
        private readonly int channels;
        private readonly int glideRuns;
        private double b0, b1, b2, a1, a2;
        private float gainDb;             // what the coefficients are for
        private float goalDb;
        private int runsLeft;
        private bool ringing;

        /// <summary>Set by the UI thread.</summary>
        public volatile float TargetDb;

        public Band(double rate, double hz, double q, float gainDb, int channels, int glideRuns)
        {
            double w = 2 * Math.PI * hz / rate;
            cos = Math.Cos(w);
            alpha = Math.Sin(w) / (2 * q);
            this.channels = channels;
            this.glideRuns = glideRuns;
            this.gainDb = goalDb = TargetDb = gainDb;
            s1 = new double[channels];
            s2 = new double[channels];
            SetCoefficients();
        }

        private void SetCoefficients()
        {
            double a = Math.Pow(10, gainDb / 40), scale = 1 / (1 + alpha / a);
            b0 = (1 + alpha * a) * scale;
            b1 = a1 = -2 * cos * scale;
            b2 = (1 - alpha * a) * scale;
            a2 = (1 - alpha / a) * scale;
        }

        public void Process(Span<float> x)
        {
            float target = TargetDb;
            if (target != goalDb)
            {
                goalDb = target;
                runsLeft = glideRuns;
            }
            for (int run = RunFrames * channels; x.Length > 0; x = x[Math.Min(run, x.Length)..])
            {
                if (gainDb == 0f && runsLeft == 0 && !ringing) return;
                var part = x[..Math.Min(run, x.Length)];
                if (runsLeft > 0) Glide(part);
                else Steady(part);
            }
        }

        private void Steady(Span<float> x)
        {
            double limit = gainDb == 0f ? Inaudible : Silent;
            bool any = false;
            for (int c = 0; c < channels; c++)
            {
                double z1 = s1[c], z2 = s2[c], n0 = b0, n1 = b1, n2 = b2, d1 = a1, d2 = a2;
                for (int i = c; i < x.Length; i += channels)
                {
                    double v = x[i], y = n0 * v + z1;
                    z1 = n1 * v - d1 * y + z2;
                    z2 = n2 * v - d2 * y;
                    x[i] = (float)y;
                }
                any |= Keep(c, z1, z2, limit);
            }
            ringing = any;
        }

        /// <summary>The same with coefficients moving in a line to those of the next step of the glide.</summary>
        private void Glide(Span<float> x)
        {
            double n0 = b0, n1 = b1, n2 = b2, d1 = a1, d2 = a2;
            gainDb = runsLeft == 1 ? goalDb : gainDb + (goalDb - gainDb) / runsLeft;
            runsLeft--;
            SetCoefficients();
            double step = (double)channels / x.Length;
            double m0 = (b0 - n0) * step, m1 = (b1 - n1) * step, m2 = (b2 - n2) * step;
            double e1 = (a1 - d1) * step, e2 = (a2 - d2) * step;
            for (int c = 0; c < channels; c++)
            {
                double z1 = s1[c], z2 = s2[c];
                int k = 0;
                for (int i = c; i < x.Length; i += channels)
                {
                    k++;
                    double v = x[i], y = (n0 + k * m0) * v + z1;
                    z1 = (n1 + k * m1) * v - (d1 + k * e1) * y + z2;
                    z2 = (n2 + k * m2) * v - (d2 + k * e2) * y;
                    x[i] = (float)y;
                }
                Keep(c, z1, z2, Silent);
            }
            ringing = true;
        }

        /// <summary>Stores the state, or zero when it is below the limit or no longer a number. True when it is kept.</summary>
        private bool Keep(int channel, double z1, double z2, double limit)
        {
            double size = Math.Abs(z1) + Math.Abs(z2);
            bool keep = size > limit && size < 1e9;
            s1[channel] = keep ? z1 : 0;
            s2[channel] = keep ? z2 : 0;
            return keep;
        }
    }
}
