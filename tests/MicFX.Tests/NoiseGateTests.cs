using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

public class NoiseGateTests
{
    private const int Rate = TestSignals.Rate;
    private const float Pilot = 1e-5f; // -100 dBFS

    /// <summary>
    /// The gate's gain over time. Its gain is the same for both channels, so a
    /// constant far below the threshold on the second one shows it exactly.
    /// </summary>
    private static float[] Gain(float[] x, float thresholdDb)
    {
        var gate = new NoiseGateSampleProvider(TestSignals.Stereo(n => (x[n], Pilot))) { Enabled = true, ThresholdDb = thresholdDb };
        var y = TestSignals.ReadAll(gate, 2 * x.Length);
        return Enumerable.Range(0, x.Length).Select(i => y[2 * i + 1] / Pilot).ToArray();
    }

    /// <summary>How often the gain starts to rise and to fall.</summary>
    private static (int Openings, int Closings) Turns(float[] gain, int from)
    {
        int openings = 0, closings = 0, direction = 0;
        for (int i = from + 1; i < gain.Length; i++)
        {
            int now = gain[i] > gain[i - 1] + 1e-6f ? 1 : gain[i] < gain[i - 1] - 1e-6f ? -1 : 0;
            if (now == 0 || now == direction) continue;
            direction = now;
            if (now > 0) openings++;
            else closings++;
        }
        return (openings, closings);
    }

    /// <summary>A low voice that dies away by 40 dB over the threshold: one closing, no chatter.</summary>
    [Theory]
    [InlineData(85, 0.8)]
    [InlineData(85, 2.0)]
    [InlineData(120, 1.5)]
    public void DecayingVowel_ClosesOnce(double pitch, double seconds)
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, pitch, seconds + 1), -20);
        var noise = SyntheticVoice.Noise(x.Length, -65);
        for (int i = 0; i < x.Length; i++)
        {
            // 15% of tremor, as in a real voice that fades
            double t = i / (double)Rate;
            x[i] *= (float)(Math.Pow(10, -40 * t / seconds / 20) * (1 + 0.15 * Math.Sin(2 * Math.PI * 6 * t)));
            x[i] += noise[i];
        }
        var gain = Gain(x, -40);
        Assert.Equal(1f, gain[Rate / 10], 3);
        Assert.Equal((0, 1), Turns(gain, Rate / 10));
        Assert.InRange(gain[^1], 0.031f, 0.032f);
    }

    [Fact]
    public void Speech_IsKept_AtASensibleThreshold()
    {
        var voice = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(10), -12);
        double noiseDb = TestSignals.RmsDb(voice) - 20;
        var noise = SyntheticVoice.Noise(voice.Length, noiseDb);
        var gain = Gain(voice.Zip(noise, (v, n) => v + n).ToArray(), (float)noiseDb + 14); // the peaks of the noise are at +10
        double kept = TestSignals.RmsDb(voice.Zip(gain, (v, g) => v * g).ToArray()) - TestSignals.RmsDb(voice);
        Assert.True(kept > 10 * Math.Log10(0.99), $"{100 * Math.Pow(10, kept / 10):F2}% of the energy kept");
        // Six syllables with 60 ms dips make a sentence: it closes between sentences only.
        Assert.InRange(Turns(gain, Rate / 4).Closings, 1, 10 / 1.8 + 1);
    }

    [Fact]
    public void OpensIn3ms_HoldsFor200_ClosesIn120_To30dB()
    {
        // 1 kHz bursts: 200 ms of silence, 300 ms at -20 dBFS, silence.
        var x = new float[Rate * 3 / 2];
        int on = Rate / 5, off = Rate / 2;
        for (int i = on; i < off; i++) x[i] = 0.1f * (float)Math.Sin(2 * Math.PI * 1000 * (i - on) / Rate);
        var gain = Gain(x, -40);

        Assert.Equal(-30, 20 * Math.Log10(gain[on - 1]), 1);
        int opened = Array.FindIndex(gain, on, g => g >= 0.999f) - on;
        Assert.InRange(opened, 0, Rate * 4 / 1000);
        int closing = Array.FindIndex(gain, off, g => g < 0.999f) - off;
        // The level needs 160 ms to fall by the 26 dB from the burst to the closing threshold (50 ms release).
        Assert.InRange(closing * 1000 / Rate, 200, 370);
        int closed = Array.FindIndex(gain, off, g => g < 0.032f) - off;
        Assert.InRange((closed - closing) * 1000 / Rate, 115, 125);
    }

    /// <summary>
    /// A level between the two thresholds does not open the gate. After a word
    /// it keeps it open, but for a second only: that long it can be the end of
    /// the word, after that it is noise.
    /// </summary>
    [Fact]
    public void BetweenTheThresholds_TheGateStaysOpenForASecond()
    {
        // The envelope of a steady sine is about 1.5 dB below its peak, so -42 dBFS sits between -40 and -46.
        var x = new float[Rate * 4];
        int off = Rate + Rate / 5;
        for (int i = 0; i < x.Length; i++)
        {
            float level = i >= Rate && i < off ? 0.1f : 0.0079f;
            x[i] = level * (float)Math.Sin(2 * Math.PI * 500 * i / Rate);
        }
        var gain = Gain(x, -40);
        Assert.InRange(gain[Rate - 1], 0.031f, 0.032f);
        Assert.Equal(1f, gain[off + Rate], 4);
        Assert.InRange(gain[off + 2 * Rate], 0.031f, 0.032f);
    }

    [Fact]
    public void SwitchingOff_OpensWithoutAStep_ThenPassesThrough()
    {
        const float level = 0.005f;
        var gate = new NoiseGateSampleProvider(TestSignals.Mono(_ => level)) { Enabled = true, ThresholdDb = -40 };
        var y = TestSignals.ReadAll(gate, Rate);
        Assert.Equal(-30, 20 * Math.Log10(y[^1] / level), 1);
        gate.Enabled = false;
        var after = TestSignals.ReadAll(gate, 480);
        float previous = y[^1];
        foreach (float v in after)
        {
            Assert.InRange(v - previous, 0f, 0.01f * level);
            previous = v;
        }
        Assert.Equal(level, after[^1]);
        Assert.All(TestSignals.ReadAll(gate, 480), v => Assert.Equal(level, v));
    }
}
