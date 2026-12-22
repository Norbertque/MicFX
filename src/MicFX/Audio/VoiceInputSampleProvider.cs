using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// First stage of the voice chain: one clean mono channel out of whatever the
/// microphone delivers.
///
/// Low cut: 80 Hz, 24 dB per octave (4th-order Butterworth). Rumble, desk knocks
/// and plosives below the voice would otherwise drive the gate, the leveler and
/// the noise estimate. The lowest male voices start around 85 Hz.
///
/// Stereo to mono: a plain average is right only when both channels carry the
/// same signal. With an audio interface that has the microphone on input 1 it
/// costs 6 dB, and with one channel inverted it cancels the voice. So the
/// channels are compared in 10 ms frames, only while somebody speaks, and the
/// output is the average or the louder channel. The choice has hysteresis and
/// changes with a 20 ms crossfade. Costs 0.06% of a core for a
/// mono source, 0.18% for stereo.
/// </summary>
public sealed class VoiceInputSampleProvider : ISampleProvider
{
    public const float LowCutHz = 80f;

    private const float FrameMs = 10f;
    private const float CrossfadeMs = 20f;
    private const float SmallestShare = 0.02f;  // of a new frame in the statistics: about 0.5 s of speech
    private const int FramesToDecide = 3;
    private const float QuietestFrame = 1e-9f;  // mean square, -90 dBFS
    private const float LoudestMemory = 0.01f;  // -20 dBFS; a knock must not keep later speech from counting
    private const float MemoryDecay = 0.9994f;  // per frame, 0.25 dB/s

    private readonly ISampleProvider source;
    private readonly int sourceChannels;
    private readonly HighPass left, right;
    private readonly float[] input;       // stereo sources only
    private readonly int frameLength;
    private readonly float weightStep;

    private float leftWeight = 0.5f, rightWeight = 0.5f;

    private enum Mix { Average, Left, Right }
    private Mix mix = Mix.Average;
    private int frameFill;
    private double leftEnergy, rightEnergy, product;
    private float loudness;               // of the loudest recent frame
    private int framesCounted;
    private float leftShare = 0.5f;       // of the energy
    private float correlation;

    /// <summary>Mono at the source's rate.</summary>
    public WaveFormat WaveFormat { get; }

    public VoiceInputSampleProvider(ISampleProvider source)
    {
        this.source = source;
        sourceChannels = source.WaveFormat.Channels;
        if (sourceChannels > 2) throw new NotSupportedException("Only mono and stereo sources are supported.");
        int rate = source.WaveFormat.SampleRate;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        left = new HighPass(rate, LowCutHz);
        right = new HighPass(rate, LowCutHz);
        frameLength = (int)(FrameMs * rate / 1000f);
        weightStep = 1f / (CrossfadeMs * rate / 1000f);
        input = new float[sourceChannels == 2 ? 2 * frameLength : 0];
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (sourceChannels == 1)
        {
            int read = source.Read(buffer, offset, count);
            left.Process(buffer.AsSpan(offset, read), 1);
            return read;
        }

        int done = 0;
        while (done < count)
        {
            int n = source.Read(input, 0, 2 * Math.Min(count - done, frameLength - frameFill)) / 2;
            if (n == 0) break;
            Downmix(input.AsSpan(0, 2 * n), buffer.AsSpan(offset + done, n));
            done += n;
        }
        return done;
    }

    private void Downmix(Span<float> stereo, Span<float> mono)
    {
        left.Process(stereo, 2);
        right.Process(stereo[1..], 2);

        float leftGoal = mix switch { Mix.Average => 0.5f, Mix.Left => 1f, _ => 0f };
        float rightGoal = 1f - leftGoal;
        double ll = 0, rr = 0, lr = 0;
        for (int i = 0; i < mono.Length; i++)
        {
            float l = stereo[2 * i], r = stereo[2 * i + 1];
            ll += l * l;
            rr += r * r;
            lr += l * r;
            leftWeight += Math.Clamp(leftGoal - leftWeight, -weightStep, weightStep);
            rightWeight += Math.Clamp(rightGoal - rightWeight, -weightStep, weightStep);
            mono[i] = leftWeight * l + rightWeight * r;
        }
        leftEnergy += ll;
        rightEnergy += rr;
        product += lr;
        frameFill += mono.Length;
        if (frameFill == frameLength)
        {
            CountFrame((float)(leftEnergy / frameLength), (float)(rightEnergy / frameLength), (float)(product / frameLength));
            leftEnergy = rightEnergy = product = 0;
            frameFill = 0;
        }
    }

    /// <summary>
    /// Every frame of speech has one vote, however loud it is. Frames 20 dB
    /// below the recent speech are pauses: there an open input with nothing
    /// connected may well be louder than the microphone.
    /// </summary>
    private void CountFrame(float l, float r, float lr)
    {
        float level = MathF.Max(l, r);
        if (!(level > QuietestFrame && float.IsFinite(level))) return; // silence, or a NaN from the driver
        if (level > 10f * loudness) framesCounted = 0; // much louder than so far: what was counted was noise
        loudness = MathF.Min(MathF.Max(level, loudness * MemoryDecay), LoudestMemory);
        if (level < 0.01f * loudness) return;

        framesCounted++;
        float share = MathF.Max(1f / framesCounted, SmallestShare);
        leftShare += (l / (l + r) - leftShare) * share;
        correlation += (lr / MathF.Sqrt(l * r + 1e-24f) - correlation) * share;
        if (framesCounted < FramesToDecide) return;

        // 0.87 of the energy is 8 dB more than the other channel, 0.8 is 6 dB, 0.7 is 4 dB.
        float louder = MathF.Max(leftShare, 1f - leftShare);
        bool same = mix == Mix.Average
            ? louder < 0.87f && correlation > 0.4f
            : louder < 0.8f && correlation > 0.7f;
        if (same) mix = Mix.Average;
        else if (mix == Mix.Average) mix = leftShare >= 0.5f ? Mix.Left : Mix.Right;
        else if (louder > 0.7f) mix = leftShare >= 0.5f ? Mix.Left : Mix.Right;
    }

    /// <summary>
    /// 4th-order Butterworth high-pass as two biquads. In double precision: at
    /// 80 Hz the poles are so close to 1 that float state adds audible noise.
    /// </summary>
    private sealed class HighPass
    {
        private readonly Section first, second;

        public HighPass(double rate, double hz)
        {
            first = new Section(rate, hz, 1 / (2 * Math.Cos(Math.PI / 8)));
            second = new Section(rate, hz, 1 / (2 * Math.Cos(3 * Math.PI / 8)));
        }

        /// <summary>Filters every <paramref name="stride"/>th sample in place.</summary>
        public void Process(Span<float> x, int stride)
        {
            // In runs, so that the check for a dying tail happens often enough.
            for (int run = 256 * stride; x.Length > run; x = x[run..]) Run(x[..run], stride);
            Run(x, stride);
        }

        private void Run(Span<float> x, int stride)
        {
            double b = first.B, a1 = first.A1, a2 = first.A2, s1 = first.S1, s2 = first.S2;
            double d = second.B, c1 = second.A1, c2 = second.A2, t1 = second.S1, t2 = second.S2;
            for (int i = 0; i < x.Length; i += stride)
            {
                double u = b * x[i], y = u + s1;
                s1 = -2 * u - a1 * y + s2;
                s2 = u - a2 * y;
                double v = d * y, z = v + t1;
                t1 = -2 * v - c1 * z + t2;
                t2 = v - c2 * z;
                x[i] = (float)z;
            }
            first.Keep(s1, s2);
            second.Keep(t1, t2);
        }

        private sealed class Section
        {
            public readonly double B, A1, A2; // numerator B * (1, -2, 1)
            public double S1, S2;

            public Section(double rate, double hz, double q)
            {
                double w = 2 * Math.PI * hz / rate, alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
                B = (1 + Math.Cos(w)) / 2 / a0;
                A1 = -2 * Math.Cos(w) / a0;
                A2 = (1 - alpha) / a0;
            }

            /// <summary>
            /// Cuts the tail at -300 dB, long before it gets denormal (which
            /// makes every operation 50 times slower), and drops a state that a
            /// bad input sample has made infinite or NaN.
            /// </summary>
            public void Keep(double s1, double s2)
            {
                double size = Math.Abs(s1) + Math.Abs(s2);
                bool usable = size > 1e-15 && size < 1e9;
                S1 = usable ? s1 : 0;
                S2 = usable ? s2 : 0;
            }
        }
    }
}
