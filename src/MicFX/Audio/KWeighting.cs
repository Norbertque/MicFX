namespace MicFX.Audio;

/// <summary>
/// K-weighting per ITU-R BS.1770 for stereo at 48 kHz: how loud each frame is to
/// the ear. Shared by the clip measurement and the loudness guard.
/// </summary>
internal sealed class KWeighting
{
    private readonly Biquad shelfLeft = Biquad.Shelf(), shelfRight = Biquad.Shelf();
    private readonly Biquad highPassLeft = Biquad.HighPass(), highPassRight = Biquad.HighPass();

    /// <summary>The weighted power of the next frame, summed over both channels.</summary>
    public double Power(float left, float right)
    {
        double l = highPassLeft.Process(shelfLeft.Process(left));
        double r = highPassRight.Process(shelfRight.Process(right));
        return l * l + r * r;
    }

    public void Reset()
    {
        shelfLeft.Reset();
        shelfRight.Reset();
        highPassLeft.Reset();
        highPassRight.Reset();
    }

    /// <summary>Direct-form I biquad in double precision (coefficients for 48 kHz).</summary>
    private sealed class Biquad
    {
        private readonly double b0, b1, b2, a1, a2;
        private double x1, x2, y1, y2;

        private Biquad(double b0, double b1, double b2, double a1, double a2)
        {
            this.b0 = b0; this.b1 = b1; this.b2 = b2; this.a1 = a1; this.a2 = a2;
        }

        // ITU-R BS.1770-4, stage 1: head-related high-shelf pre-filter.
        public static Biquad Shelf() => new(1.53512485958697, -2.69169618940638, 1.19839281085285,
                                             -1.69065929318241, 0.73248077421585);

        // Stage 2: RLB high-pass.
        public static Biquad HighPass() => new(1.0, -2.0, 1.0, -1.99004745483398, 0.99007225036621);

        /// <summary>Forgets the past.</summary>
        public void Reset() => x1 = x2 = y1 = y2 = 0;

        public double Process(double x)
        {
            double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = x;
            y2 = y1; y1 = y;
            return y;
        }
    }
}
