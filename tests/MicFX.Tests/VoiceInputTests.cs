using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

public class VoiceInputTests
{
    private const int Rate = TestSignals.Rate;

    private static double GainDb(double hz)
    {
        var p = new VoiceInputSampleProvider(TestSignals.Mono(n => 0.5f * (float)Math.Sin(2 * Math.PI * hz * n / Rate)));
        var y = TestSignals.ReadAll(p, 2 * Rate);
        return TestSignals.RmsDb(y.AsSpan(Rate)) - 20 * Math.Log10(0.5 / Math.Sqrt(2));
    }

    [Fact]
    public void LowCut_RemovesRumble_KeepsTheVoice()
    {
        Assert.True(GainDb(20) < -45, $"20 Hz: {GainDb(20):F1} dB");
        Assert.True(GainDb(50) < -15, $"50 Hz: {GainDb(50):F1} dB");
        Assert.InRange(GainDb(80), -3.2, -2.8);
        Assert.InRange(GainDb(100), -1.0, 0.0);
        Assert.InRange(GainDb(200), -0.05, 0.05);
        Assert.InRange(GainDb(1000), -0.001, 0.001);
        Assert.InRange(GainDb(15000), -0.001, 0.001);
    }

    private static readonly float[] Voice = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(6), -6);

    /// <summary>The voice through the low cut only: what every kind of source should give.</summary>
    private static float[] Expected() => TestSignals.ReadAll(new VoiceInputSampleProvider(TestSignals.FromArray(Voice)), Voice.Length);

    private static float[] Downmix(Func<int, (float L, float R)> f)
    {
        var p = new VoiceInputSampleProvider(TestSignals.Stereo(n => f((int)n)));
        Assert.Equal(1, p.WaveFormat.Channels);
        return TestSignals.ReadAll(p, Voice.Length);
    }

    private static double DifferenceDb(float[] y, float[] expected, int from) =>
        TestSignals.RmsDb(y.Zip(expected, (a, b) => a - b).Skip(from).ToArray()) - TestSignals.RmsDb(expected.AsSpan(from));

    [Fact]
    public void DualMono_IsTheSameSignal()
    {
        var y = Downmix(n => (Voice[n], Voice[n]));
        Assert.True(DifferenceDb(y, Expected(), 0) < -100);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneConnectedInput_KeepsItsLevel(bool onLeft)
    {
        // The other input is open and hisses at -70 dBFS.
        var noise = SyntheticVoice.Noise(Voice.Length, -70);
        var y = Downmix(n => onLeft ? (Voice[n], noise[n]) : (noise[n], Voice[n]));
        // The first word starts at 200 ms and may take 60 ms to get to full level.
        Assert.True(DifferenceDb(y, Expected(), Rate * 260 / 1000) < -80,
            $"{DifferenceDb(y, Expected(), Rate * 260 / 1000):F1} dB off");
        double level = TestSignals.RmsDb(y.AsSpan(Rate / 5)) - TestSignals.RmsDb(Expected().AsSpan(Rate / 5));
        Assert.InRange(level, -0.5, 0.1);
    }

    [Fact]
    public void InvertedChannel_DoesNotCancel()
    {
        var y = Downmix(n => (Voice[n], -Voice[n]));
        double level = TestSignals.RmsDb(y.AsSpan(Rate / 4)) - TestSignals.RmsDb(Expected().AsSpan(Rate / 4));
        Assert.InRange(level, -0.2, 0.1);
    }

    /// <summary>
    /// In a pause the open input can be the louder one. That must not make the
    /// choice, or the next word would start on the wrong channel.
    /// </summary>
    [Fact]
    public void LouderNoiseOnTheOtherInput_DoesNotWinInPauses()
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, 22), -12);
        Array.Clear(x, Rate, 20 * Rate); // speech, 20 s of pause, speech
        var room = SyntheticVoice.Noise(x.Length, -75, 1);
        var hum = SyntheticVoice.Noise(x.Length, -50, 2);
        var p = new VoiceInputSampleProvider(TestSignals.Stereo(n => (x[n] + room[n], hum[n])));
        var y = TestSignals.ReadAll(p, x.Length);
        Assert.True(TestSignals.RmsDb(y.AsSpan(2 * Rate, 18 * Rate)) < -70);
        double start = TestSignals.RmsDb(y.AsSpan(21 * Rate, Rate / 50)) - TestSignals.RmsDb(x.AsSpan(21 * Rate, Rate / 50));
        Assert.InRange(start, -0.5, 0.5);
    }

    /// <summary>
    /// The voice moves from both channels to one and to the other (a cable is
    /// replugged): the output follows within a second, without a step.
    /// </summary>
    [Fact]
    public void Changes_AreCrossfaded()
    {
        const double hz = 200;
        double w = 2 * Math.PI * hz / Rate;
        var p = new VoiceInputSampleProvider(TestSignals.Stereo(n =>
        {
            float v = 0.4f * (float)Math.Sin(w * n);
            return (n / (2 * Rate)) switch { 0 => (v, v), 1 => (v, 0.02f * v), 2 => (0.02f * v, v), _ => (v, -v) };
        }));
        var y = TestSignals.ReadAll(p, 8 * Rate);
        for (int second = 1; second < 8; second += 2)
            Assert.InRange(TestSignals.RmsDb(y.AsSpan(second * Rate, Rate)) - 20 * Math.Log10(0.4 / Math.Sqrt(2)), -0.1, 0.1);
        for (int i = 2; i < y.Length; i++)
        {
            if (i % (2 * Rate) < 5) continue; // the input itself changes level here, at a zero crossing
            Assert.True(Math.Abs(y[i] - 2 * y[i - 1] + y[i - 2]) < 3 * w * w * 0.4, $"click at sample {i}");
        }
    }

    [Fact]
    public void AfterSilence_NothingIsDenormal()
    {
        var p = new VoiceInputSampleProvider(TestSignals.Stereo(n => n < Rate ? (Voice[n], 0.5f * Voice[n]) : (0f, 0f)));
        var y = TestSignals.ReadAll(p, 8 * Rate);
        Assert.DoesNotContain(y, v => v != 0f && Math.Abs(v) < 1.2e-38f);
        Assert.All(y[(4 * Rate)..], v => Assert.Equal(0f, v));
    }

    [Fact]
    public void OneBadSample_DoesNotStick()
    {
        var p = new VoiceInputSampleProvider(TestSignals.Stereo(n => n == 1000 ? (float.NaN, 0f) : (Voice[n], Voice[n])));
        var y = TestSignals.ReadAll(p, Rate * 2);
        Assert.All(y[2000..], v => Assert.True(float.IsFinite(v)));
        Assert.True(TestSignals.RmsDb(y.AsSpan(Rate)) > -30);
    }
}
