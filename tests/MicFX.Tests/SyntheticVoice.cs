namespace MicFX.Tests;

/// <summary>
/// Speech-like test signals: a pulse train through formant resonators, which
/// has the peaks and the spectral gaps of a voice that sines do not have.
/// </summary>
internal static class SyntheticVoice
{
    private const int Rate = TestSignals.Rate;

    public static readonly double[] A = { 700, 1150, 2500, 3500 };
    public static readonly double[] I = { 280, 2250, 2900, 3600 };
    public static readonly double[] U = { 310, 850, 2300, 3300 };

    /// <summary>A held vowel, scaled to a peak of 1. The pitch drifts by 3% so that it is not a perfect loop.</summary>
    public static float[] Vowel(double[] formants, double pitch, double seconds)
    {
        var x = new double[(int)(seconds * Rate)];
        for (double next = 0; next < x.Length; next += Rate / (pitch * (1 + 0.03 * Math.Sin(2 * Math.PI * 2.3 * next / Rate))))
            x[(int)next] = 1;
        OnePole(x, 100);
        OnePole(x, 2000);
        foreach (double f in formants) Resonator(x, f, 60 + 0.04 * f);
        return Normalize(x);
    }

    /// <summary>A hummed /m/: nearly all of it below 500 Hz.</summary>
    public static float[] Nasal(double pitch, double seconds)
    {
        var x = new double[(int)(seconds * Rate)];
        for (double next = 0; next < x.Length; next += Rate / pitch) x[(int)next] = 1;
        OnePole(x, 100);
        OnePole(x, 400);
        OnePole(x, 400);
        Resonator(x, 260, 60);
        return Normalize(x);
    }

    /// <summary>An /s/: noise around 6.5 kHz.</summary>
    public static float[] Hiss(double seconds, int seed = 1)
    {
        var rng = new Random(seed);
        var x = new double[(int)(seconds * Rate)];
        for (int i = 0; i < x.Length; i++) x[i] = rng.NextDouble() * 2 - 1;
        Resonator(x, 5500, 1500);
        Resonator(x, 7500, 2000);
        for (int pass = 0; pass < 2; pass++)
        {
            double previous = 0;
            for (int i = 0; i < x.Length; i++) (x[i], previous) = (x[i] - previous, x[i]);
        }
        return Normalize(x);
    }

    /// <summary>
    /// "Sentences": syllables of 180 ms with varied vowels, pitch and level
    /// (12 dB range), a 60 ms dip after each and a 400 ms pause after every
    /// sixth. Peak 1.
    /// </summary>
    public static float[] Sentences(double seconds, double pitch = 130, int seed = 1)
    {
        var rng = new Random(seed);
        var vowels = new[] { A, I, U };
        var x = new double[(int)(seconds * Rate)];
        int at = Rate / 5;
        for (int syllable = 0; at < x.Length; syllable++)
        {
            var v = Vowel(vowels[rng.Next(3)], pitch * (0.85 + 0.3 * rng.NextDouble()), 0.18);
            double level = Math.Pow(10, -12 * rng.NextDouble() / 20);
            for (int i = 0; i < v.Length && at + i < x.Length; i++)
            {
                double envelope = Math.Min(1, i / (0.02 * Rate)) * Math.Min(1, (v.Length - i) / (0.06 * Rate));
                x[at + i] = v[i] * level * envelope;
            }
            at += v.Length + Rate * 60 / 1000 + (syllable % 6 == 5 ? Rate * 400 / 1000 : 0);
        }
        return Normalize(x);
    }

    /// <summary>Gaussian white noise at the given RMS level.</summary>
    public static float[] Noise(int length, double rmsDb, int seed = 1)
    {
        var rng = new Random(seed);
        double scale = Math.Pow(10, rmsDb / 20);
        var x = new float[length];
        for (int i = 0; i < length; i++)
            x[i] = (float)(scale * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble()));
        return x;
    }

    /// <summary>Scales a signal so that its largest sample is at <paramref name="peakDb"/>.</summary>
    public static float[] AtPeak(float[] x, double peakDb)
    {
        float scale = (float)(Math.Pow(10, peakDb / 20) / x.Max(MathF.Abs));
        return x.Select(v => v * scale).ToArray();
    }

    /// <summary>Scales a signal to an RMS level.</summary>
    public static float[] AtRms(float[] x, double rmsDb)
    {
        float scale = (float)Math.Pow(10, (rmsDb - TestSignals.RmsDb(x)) / 20);
        return x.Select(v => v * scale).ToArray();
    }

    private static void OnePole(double[] x, double hz)
    {
        double a = Math.Exp(-2 * Math.PI * hz / Rate), y = 0;
        for (int i = 0; i < x.Length; i++) x[i] = y = (1 - a) * x[i] + a * y;
    }

    private static void Resonator(double[] x, double hz, double bandwidth)
    {
        double r = Math.Exp(-Math.PI * bandwidth / Rate);
        double a1 = 2 * r * Math.Cos(2 * Math.PI * hz / Rate), a2 = -r * r;
        double y1 = 0, y2 = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double y = (1 - a1 - a2) * x[i] + a1 * y1 + a2 * y2;
            y2 = y1;
            x[i] = y1 = y;
        }
    }

    private static float[] Normalize(double[] x)
    {
        double peak = x.Max(Math.Abs);
        return x.Select(v => (float)(v / peak)).ToArray();
    }
}
