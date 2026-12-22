using MicFX.Audio;
using NAudio.Dsp;
using Xunit;

namespace MicFX.Tests;

public class EqualizerTests
{
    private const int Rate = TestSignals.Rate;

    private static float Sine(long n, double hz) => 0.1f * (float)Math.Sin(2 * Math.PI * hz * n / Rate);

    /// <summary>
    /// How far y is from a sine of the given frequency whose level changes
    /// slowly: y[n] - 2 cos(w) y[n-1] + y[n-2] is zero for a steady sine, small
    /// while its level glides, and as large as the step when there is one.
    /// </summary>
    private static double LargestJump(IReadOnlyList<float> y, double hz)
    {
        double c = 2 * Math.Cos(2 * Math.PI * hz / Rate), largest = 0;
        for (int i = 2; i < y.Count; i++) largest = Math.Max(largest, Math.Abs(y[i] - c * y[i - 1] + y[i - 2]));
        return largest;
    }

    private static List<float> Run(EqualizerSampleProvider eq, int blocks, Action<int> beforeBlock)
    {
        var y = new List<float>();
        var block = new float[480];
        for (int b = 0; b < blocks; b++)
        {
            beforeBlock(b);
            Assert.Equal(block.Length, eq.Read(block, 0, block.Length));
            y.AddRange(block);
        }
        return y;
    }

    /// <summary>A slider dragged up and down over its whole range on a tone at its centre.</summary>
    [Theory]
    [InlineData(1, 62.5)]
    [InlineData(3, 250)]
    [InlineData(5, 1000)]
    public void DraggingASlider_DoesNotClick(int band, double hz)
    {
        var eq = new EqualizerSampleProvider(TestSignals.Mono(n => Sine(n, hz)), 10);
        var y = Run(eq, 200, b => eq.SetGain(band, 15f * MathF.Sin(b * 0.1f)));
        double jump = LargestJump(y.Skip(480).ToList(), hz);
        Assert.True(jump < 2e-4, $"{jump:E1} for a sine of 0.1 to 0.56");
    }

    [Fact]
    public void OneBigStep_DoesNotClick()
    {
        var eq = new EqualizerSampleProvider(TestSignals.Mono(n => Sine(n, 1000)), 10);
        var y = Run(eq, 100, b =>
        {
            if (b == 20) eq.SetGain(5, 12f);
            if (b == 40) eq.SetGain(5, -12f);
            if (b == 60) eq.SetGain(5, 0f);
        });
        Assert.True(LargestJump(y.Skip(480).ToList(), 1000) < 1e-3);
        Assert.Equal(12, 20 * Math.Log10(y.Skip(480 * 30).Take(480).Max() / 0.1), 1);
        Assert.Equal(-12, 20 * Math.Log10(y.Skip(480 * 50).Take(480).Max() / 0.1), 1);
        // Back at 0 dB the band drops out and the signal passes through exactly.
        for (int i = 480 * 80; i < y.Count; i++) Assert.Equal(Sine(i, 1000), y[i]);
    }

    [Fact]
    public void ChangingTheBandCount_DoesNotClick()
    {
        var gains = Enumerable.Range(0, 20).Select(b => b % 2 == 0 ? 9f : -6f).ToArray();
        var eq = new EqualizerSampleProvider(TestSignals.Mono(n => Sine(n, 700)), 10, gains);
        int[] counts = { 20, 10, 15, 12 };
        var y = Run(eq, 200, b =>
        {
            if (b % 20 == 10) eq.SetBands(counts[b / 20 % 4], gains);
            if (b % 20 == 11) eq.SetGain(4, b % 40 == 11 ? 3f : -3f); // goes to the new layout, in mid-fade
        });
        double jump = LargestJump(y.Skip(4800).ToList(), 700);
        Assert.True(jump < 1e-3, $"{jump:E1}");
    }

    [Fact]
    public void TheLastLayoutSetWins()
    {
        var eq = new EqualizerSampleProvider(TestSignals.Mono(n => Sine(n, 1000)), 10);
        eq.SetBands(10, Enumerable.Repeat(6f, 10).ToArray());
        eq.SetBands(10, new float[10]);
        eq.SetGain(5, 9f);
        var y = Run(eq, 30, _ => { });
        Assert.Equal(9, 20 * Math.Log10(y.Skip(480 * 20).Max() / 0.1), 1);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public void AfterSpeech_SilenceHasNoDenormals(int bands)
    {
        var voice = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(1), -6);
        var eq = new EqualizerSampleProvider(TestSignals.Mono(n => n < voice.Length ? voice[n] : 0f), bands,
            Enumerable.Range(0, bands).Select(b => b % 2 == 0 ? 8f : -8f).ToArray());
        var y = TestSignals.ReadAll(eq, Rate * 20);
        int denormal = y.Count(v => v != 0f && Math.Abs(v) < 1.2e-38f);
        Assert.Equal(0, denormal);
        Assert.DoesNotContain(y.TakeLast(Rate * 10), v => v != 0f);
    }

    /// <summary>The settled response is that of NAudio's peaking filters, which 1.13.0 used.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(13)]
    [InlineData(20)]
    public void Response_IsUnchanged(int bands)
    {
        var rng = new Random(bands);
        var gains = Enumerable.Range(0, bands).Select(b => b == 2 ? 0f : (float)(rng.NextDouble() * 30 - 15)).ToArray();
        var freqs = EqualizerSampleProvider.BuildFrequencies(bands);
        float ratio = MathF.Pow(2f, 9f / (bands - 1));
        float q = MathF.Sqrt(ratio) / (ratio - 1f);

        // Gains set at the start and gains set later must settle to the same.
        var seeded = new EqualizerSampleProvider(TestSignals.Mono(n => n == Rate ? 1f : 0f), bands, gains);
        var moved = new EqualizerSampleProvider(TestSignals.Mono(n => n == Rate ? 1f : 0f), bands);
        for (int b = 0; b < bands; b++) moved.SetGain(b, gains[b]);
        var filters = freqs.Zip(gains).Where(f => f.Second != 0f).Select(f => BiQuadFilter.PeakingEQ(Rate, f.First, q, f.Second)).ToArray();

        var a = TestSignals.ReadAll(seeded, 2 * Rate);
        var c = TestSignals.ReadAll(moved, 2 * Rate);
        for (int i = Rate; i < 2 * Rate; i++)
        {
            float expected = i == Rate ? 1f : 0f;
            foreach (var f in filters) expected = f.Transform(expected);
            Assert.True(Math.Abs(a[i] - expected) < 1e-5, $"sample {i - Rate}: {a[i]} instead of {expected}");
            Assert.True(Math.Abs(c[i] - expected) < 1e-5, $"sample {i - Rate}: {c[i]} instead of {expected}");
        }
    }

    [Fact]
    public void Stereo_ChannelsAreFilteredApart()
    {
        var gains = new float[] { 3, -4, 5, 0, 7, -8, 2, 1, -6, 4 };
        var voice = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(1), -6);
        var both = new EqualizerSampleProvider(TestSignals.Stereo(n => (voice[n], voice[voice.Length - 1 - n])), 10, gains);
        var left = new EqualizerSampleProvider(TestSignals.Mono(n => voice[n]), 10, gains);
        var right = new EqualizerSampleProvider(TestSignals.Mono(n => voice[voice.Length - 1 - n]), 10, gains);
        var y = TestSignals.ReadAll(both, 2 * voice.Length);
        var l = TestSignals.ReadAll(left, voice.Length);
        var r = TestSignals.ReadAll(right, voice.Length);
        for (int i = 0; i < l.Length; i++)
        {
            Assert.Equal(l[i], y[2 * i]);
            Assert.Equal(r[i], y[2 * i + 1]);
        }
    }

    [Fact]
    public void OneBadSample_DoesNotStick()
    {
        var eq = new EqualizerSampleProvider(TestSignals.Mono(n => n == 1000 ? float.NaN : Sine(n, 1000)), 10,
            Enumerable.Repeat(6f, 10).ToArray());
        Assert.DoesNotContain(TestSignals.ReadAll(eq, Rate)[2000..], v => !float.IsFinite(v));
    }
}
