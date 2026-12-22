using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

public class SincResamplerTests
{
    /// <summary>A signal at any rate, in chunks of odd sizes like a file or capture source.</summary>
    private sealed class Source : ISampleProvider
    {
        private readonly float[] data;
        private readonly Random rng = new(3);
        public WaveFormat WaveFormat { get; }
        public int Position { get; set; }

        public Source(float[] data, int rate, int channels = 1)
        {
            this.data = data;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(Math.Min(count, data.Length - Position), 2 * rng.Next(1, 400));
            Array.Copy(data, Position, buffer, offset, n);
            Position += n;
            return n;
        }
    }

    private static float[] Tone(int rate, double hz, int n) =>
        Enumerable.Range(0, n).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();

    /// <summary>Level of the tone in y relative to 0.5, and of everything else in it (images, aliases, distortion).</summary>
    private static (double LevelDb, double RestDb) Analyze(ReadOnlySpan<float> y, double hz, int rate)
    {
        double w = 2 * Math.PI * hz / rate, sin = 0, cos = 0;
        for (int i = 0; i < y.Length; i++)
        {
            double window = 1 - Math.Cos(2 * Math.PI * (i + 0.5) / y.Length);
            sin += window * y[i] * Math.Sin(w * i);
            cos += window * y[i] * Math.Cos(w * i);
        }
        sin *= 2.0 / y.Length;
        cos *= 2.0 / y.Length;
        double rest = 0;
        for (int i = 0; i < y.Length; i++)
        {
            double window = 1 - Math.Cos(2 * Math.PI * (i + 0.5) / y.Length);
            double r = window * (y[i] - sin * Math.Sin(w * i) - cos * Math.Cos(w * i));
            rest += r * r / 1.5;
        }
        double level = Math.Sqrt(sin * sin + cos * cos);
        return (20 * Math.Log10(level / 0.5), 10 * Math.Log10(rest / y.Length / 0.125 + 1e-20));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(32000)]
    [InlineData(16000)]
    [InlineData(96000)]
    [InlineData(192000)]
    public void Passband_IsFlat_WithoutImages(int rate)
    {
        double limit = Math.Min(18000, 0.41 * rate);
        for (int i = 0; i <= 12; i++)
        {
            double hz = 100 + (limit - 100) * i / 12;
            var p = new SincResamplingSampleProvider(new Source(Tone(rate, hz, rate / 2), rate), 48000);
            var y = TestSignals.ReadAll(p, 48000);
            Assert.InRange(y.Length, 23999, 24001);
            var (level, rest) = Analyze(y.AsSpan(2000, 20000), hz, 48000);
            Assert.True(Math.Abs(level) < 0.1, $"{hz:F0} Hz: {level:F2} dB");
            Assert.True(rest < -75, $"{hz:F0} Hz: images at {rest:F0} dB");
        }
    }

    [Theory]
    [InlineData(25000)]
    [InlineData(30000)]
    [InlineData(40000)]
    [InlineData(47000)]
    public void ReducingTheRate_RemovesWhatWouldAlias(double hz)
    {
        var p = new SincResamplingSampleProvider(new Source(Tone(96000, hz, 48000), 96000), 48000);
        var y = TestSignals.ReadAll(p, 48000);
        double db = TestSignals.RmsDb(y.AsSpan(2000, 20000)) - 20 * Math.Log10(0.5 / Math.Sqrt(2));
        Assert.True(db < -75, $"{db:F0} dB left");
    }

    [Fact]
    public void Output_IsAlignedWithTheInput_AndEndsWithIt()
    {
        // An impulse as the very last sample of the source still comes out.
        var x = new float[4410];
        x[0] = x[2205] = x[4409] = 1f;
        var p = new SincResamplingSampleProvider(new Source(x, 44100), 48000);
        var y = TestSignals.ReadAll(p, 10000);
        Assert.Equal(4800, y.Length);
        Assert.Equal(0, Array.IndexOf(y, y[..1000].Max()));
        Assert.Equal(2400, Array.IndexOf(y, y[1000..4000].Max(), 1000));
        Assert.InRange(Array.IndexOf(y, y[4000..].Max(), 4000), 4798, 4799);
        Assert.Equal(0, p.Read(y, 0, 100));
    }

    /// <summary>
    /// How AudioEngine loops a clip: read until 0, rewind the file, read on.
    /// Every pass is the whole clip, with nothing left over from the last one.
    /// </summary>
    [Fact]
    public void RewoundSource_PlaysAgainFromTheStart()
    {
        var x = Tone(44100, 440, 5000);
        var source = new Source(x, 44100);
        var p = new SincResamplingSampleProvider(source, 48000);
        var first = TestSignals.ReadAll(p, 20000);
        Assert.Equal(0, p.Read(new float[480], 0, 480));
        source.Position = 0;
        Assert.Equal(first, TestSignals.ReadAll(p, 20000));
    }

    /// <summary>A seek in the middle just goes on with the new position.</summary>
    [Fact]
    public void SeekingSource_KeepsPlaying()
    {
        var source = new Source(Tone(44100, 440, 44100), 44100);
        var p = new SincResamplingSampleProvider(source, 48000);
        var y = new float[4800];
        Assert.Equal(4800, p.Read(y, 0, 4800));
        source.Position = 30000;
        Assert.InRange(TestSignals.ReadAll(p, 48000).Length, (44100 - 30000) * 48 / 44.1 - 100, (44100 - 30000) * 48 / 44.1 + 100);
    }

    [Fact]
    public void Stereo_ChannelsStayApart()
    {
        var left = Tone(44100, 1000, 22050);
        var right = Tone(44100, 3000, 22050);
        var both = left.Zip(right, (l, r) => new[] { l, r }).SelectMany(v => v).ToArray();
        var y = TestSignals.ReadAll(new SincResamplingSampleProvider(new Source(both, 44100, 2), 48000), 96000);
        var monoLeft = TestSignals.ReadAll(new SincResamplingSampleProvider(new Source(left, 44100), 48000), 48000);
        var monoRight = TestSignals.ReadAll(new SincResamplingSampleProvider(new Source(right, 44100), 48000), 48000);
        Assert.Equal(monoLeft.Length * 2, y.Length);
        for (int i = 0; i < monoLeft.Length; i++)
        {
            Assert.Equal(monoLeft[i], y[2 * i], 5);
            Assert.Equal(monoRight[i], y[2 * i + 1], 5);
        }
    }

    [Fact]
    public void SameRate_PassesThrough()
    {
        var x = Tone(48000, 440, 4800);
        Assert.Equal(x, TestSignals.ReadAll(new SincResamplingSampleProvider(new Source(x, 48000), 48000), 48000));
    }

    /// <summary>One NaN from a driver would stay in every filter after the converter.</summary>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-1e30f)]
    public void BadSample_BecomesSilence(float bad)
    {
        var x = Tone(44100, 440, 4410);
        var y = TestSignals.ReadAll(new SincResamplingSampleProvider(new Source(x, 44100), 48000), 4800);
        x[1000] = bad;
        var z = TestSignals.ReadAll(new SincResamplingSampleProvider(new Source(x, 44100), 48000), 4800);
        for (int i = 0; i < z.Length; i++)
            Assert.True(Math.Abs(z[i] - y[i]) <= (Math.Abs(i - 1088) < 100 ? 1.5f : 0f), $"{z[i]} instead of {y[i]} at {i}");
    }

    /// <summary>
    /// The ratio may be steered while it runs: the pitch follows, the waveform
    /// stays continuous. For a sine of frequency w, y[n+1] - 2 cos(w) y[n] + y[n-1]
    /// is zero; a jump in phase or level shows up in it at full height.
    /// </summary>
    [Fact]
    public void ChangingTheRatio_IsContinuous()
    {
        var r = new SincResampler(48000, 48000, 1, 1024);
        var x = Tone(48000, 1000, 48000 * 3);
        var y = new float[48000 * 2];
        int written = 0, read = 0;
        for (int block = 0; read < y.Length; block++)
        {
            r.RateAdjustment = block % 2 == 0 ? 0.001 : -0.001;
            int n = Math.Min(480, y.Length - read);
            int need = r.FramesNeeded(n);
            r.Write(x.AsSpan(written, need));
            written += need;
            Assert.Equal(n, r.Read(y.AsSpan(read, n)));
            read += n;
        }
        double c = 2 * Math.Cos(2 * Math.PI * 1000 / 48000);
        for (int i = 101; i < y.Length; i++)
            Assert.True(Math.Abs(y[i] - c * y[i - 1] + y[i - 2]) < 0.5e-3, $"jump at {i}");
    }
}
