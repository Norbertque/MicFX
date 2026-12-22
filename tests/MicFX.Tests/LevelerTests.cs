using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

/// <summary>The voice leveler (CompressorSampleProvider): no crackle, no jump at phrase starts, no swelling pauses.</summary>
public class LevelerTests
{
    private const int Rate = TestSignals.Rate;

    private static float[] Level(float[] input, float amount, out int delay, int blockSize = 480)
    {
        var c = new CompressorSampleProvider(TestSignals.FromArray(input)) { Enabled = true };
        c.SetAmount(amount);
        delay = c.LatencySamples;
        var y = new float[input.Length];
        for (int at = 0; at < y.Length;)
        {
            int n = c.Read(y, at, Math.Min(blockSize, y.Length - at));
            Assert.True(n > 0);
            at += n;
        }
        return y;
    }

    /// <summary>300 ms of vowel and 300 ms of silence in turn, with abrupt starts.</summary>
    private static float[] Phrases(double peakDb, double seconds)
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, seconds), peakDb);
        for (int i = 0; i < x.Length; i++)
            if (i * 10L / (3 * Rate) % 2 == 0) x[i] = 0f;
        return x;
    }

    /// <summary>
    /// Up to 1.13.0 everything above 0.95 went through tanh, so 0.949 stayed
    /// and 0.951 became 0.740: a crackle on every loud vowel start.
    /// </summary>
    [Theory]
    [InlineData(50f, -6.0)]
    [InlineData(50f, -3.0)]
    [InlineData(100f, -6.0)]
    [InlineData(100f, -3.0)]
    public void LoudSpeech_HasNoStepsTheInputDoesNotHave(float amount, double peakDb)
    {
        var x = Phrases(peakDb, 4);
        var y = Level(x, amount, out int delay);

        float t = amount / 100f, threshold = -12f - 18f * t, ratio = 2f + 4f * t;
        double largestGain = Math.Pow(10, -threshold * (1 - 1 / ratio) * 0.55 / 20);
        for (int i = delay + 1; i < y.Length; i++)
        {
            double allowed = largestGain * Math.Abs(x[i - delay] - x[i - delay - 1]) + 0.01;
            Assert.True(Math.Abs(y[i] - y[i - 1]) <= allowed,
                $"step of {Math.Abs(y[i] - y[i - 1]):F3} at sample {i}, the input explains {allowed:F3}");
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(50f)]
    [InlineData(100f)]
    public void PhraseStart_IsAtItsSettledLevel(float amount)
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, 2), -6);
        Array.Clear(x, Rate / 2, Rate * 300 / 1000); // a word, 300 ms of silence, the next word
        int start = Rate / 2 + Rate * 300 / 1000;
        var y = Level(x, amount, out int delay);
        double first = y.Skip(start + delay).Take(Rate / 50).Max(MathF.Abs);
        double settled = y.Skip(start + delay + Rate).Max(MathF.Abs);
        Assert.InRange(20 * Math.Log10(first / settled), -1.0, 1.0);
    }

    /// <summary>
    /// Quiet noise between words is lifted by no more than in 1.13.0, 4.9 dB at 100,
    /// where the voice may get 13.75. Holding the last gain would keep it lower,
    /// but then a knock turns down all that is said after it.
    /// </summary>
    [Theory]
    [InlineData(50f)]
    [InlineData(100f)]
    public void Pauses_AreNotPumpedUp(float amount)
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, 3), -6);
        Array.Clear(x, Rate, Rate);
        var noise = SyntheticVoice.Noise(x.Length, -62);
        for (int i = 0; i < x.Length; i++) x[i] += noise[i];
        var y = Level(x, amount, out int delay);

        double Gain(int from, int length) =>
            TestSignals.RmsDb(y.AsSpan(from + delay, length)) - TestSignals.RmsDb(x.AsSpan(from, length));
        const int step = Rate / 20;
        for (int at = Rate + step / 2; at + step < 2 * Rate; at += step)
        {
            double pause = Gain(at, step);
            Assert.True(pause < 4.9, $"{(at - Rate) * 1000 / Rate} ms into the pause: {pause:F1} dB");
        }
    }

    /// <summary>
    /// An amount set in 1.13.0 is as loud as before on speech, within 1 dB. The
    /// old envelope depended on the pitch (it sank between the pulses of a low
    /// voice), the new detector does not, so this is the mean of four
    /// voices from 100 to 240 Hz. On recorded speech of 8 people the mean moved by less than
    /// 0.2 dB at any amount, single recordings by up to 1.7 dB.
    /// </summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(25f)]
    [InlineData(50f)]
    [InlineData(75f)]
    [InlineData(100f)]
    public void Loudness_MatchesTheOldCurve(float amount)
    {
        foreach (double peakDb in new[] { -3.0, -10.0, -18.0 })
        {
            double difference = new[] { 100.0, 130.0, 200.0, 240.0 }.Average(pitch =>
            {
                var x = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(5, pitch), peakDb);
                return Lufs(Level(x, amount, out _)) - Lufs(OldLeveler(x, amount));
            });
            Assert.True(Math.Abs(difference) < 1.0, $"peak {peakDb} dBFS: {difference:F2} dB");
        }
    }

    private static double Lufs(float[] mono)
    {
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++) stereo[2 * i] = stereo[2 * i + 1] = mono[i];
        var meter = new LoudnessMeter();
        meter.Add(stereo, stereo.Length);
        return meter.IntegratedLufs()!.Value;
    }

    /// <summary>The gain computation of 1.13.0, without its tanh.</summary>
    private static float[] OldLeveler(float[] x, float amount)
    {
        float t = amount / 100f, thresholdDb = -12f - 18f * t, ratio = 2f + 4f * t;
        float makeupDb = -thresholdDb * (1f - 1f / ratio) * 0.55f;
        float attack = MathF.Exp(-1f / (0.005f * Rate)), release = MathF.Exp(-1f / (0.090f * Rate));
        float envelopeDb = -100f;
        var y = new float[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            float peakDb = 20f * MathF.Log10(MathF.Max(MathF.Abs(x[i]), 1e-6f));
            float coef = peakDb > envelopeDb ? attack : release;
            envelopeDb = coef * envelopeDb + (1f - coef) * peakDb;
            float reductionDb = MathF.Max(envelopeDb - thresholdDb, 0f) * (1f - 1f / ratio);
            float share = Math.Clamp((envelopeDb + 65f) / 15f, 0f, 1f);
            y[i] = x[i] * MathF.Pow(10f, (makeupDb * share - reductionDb) / 20f);
        }
        return y;
    }

    /// <summary>
    /// The second difference of a 200 Hz sine is tiny, so a click stands out in
    /// it: a jump from one level to another gives half its height.
    /// </summary>
    [Fact]
    public void SwitchingOnAndOff_DoesNotClick()
    {
        const float amplitude = 0.1f;
        double w = 2 * Math.PI * 200 / Rate;
        var c = new CompressorSampleProvider(TestSignals.Mono(n => amplitude * (float)Math.Sin(w * n)));
        c.SetAmount(100);
        var y = new List<float>();
        var block = new float[480];
        for (int i = 0; i < 200; i++)
        {
            c.Enabled = i % 20 >= 10; // every 100 ms
            Assert.Equal(block.Length, c.Read(block, 0, block.Length));
            y.AddRange(block);
        }
        double steepest = 0;
        for (int i = 2; i < y.Count; i++) steepest = Math.Max(steepest, Math.Abs(y[i] - 2 * y[i - 1] + y[i - 2]));
        // The levelled sine reaches 0.1 * 13.75 dB = 0.49, so w^2 * 0.49 is its own share.
        Assert.True(steepest < 3 * w * w * 0.49, $"largest second difference {steepest:F5}");
    }

    [Fact]
    public void Off_IsBitExact_AlsoAfterHavingBeenOn()
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, 1), -6);
        var c = new CompressorSampleProvider(TestSignals.FromArray(x)) { Enabled = true };
        var y = new float[x.Length];
        c.Read(y, 0, Rate / 4);
        c.Enabled = false;
        for (int at = Rate / 4; at < y.Length; at += 480) c.Read(y, at, Math.Min(480, y.Length - at));
        Assert.Equal(x[(Rate / 2)..], y[(Rate / 2)..]);
    }

    [Fact]
    public void Delay_IsFiveMilliseconds_AndBlockSizeDoesNotMatter()
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(1), -6);
        var y = Level(x, 50, out int delay);
        Assert.Equal(CompressorSampleProvider.LookaheadMs * Rate / 1000, delay);
        Assert.Equal(y, Level(x, 50, out _, blockSize: 113));
    }

    [Fact]
    public void OneBadSample_DoesNotStick()
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, 1), -6);
        x[Rate / 4] = float.NaN;
        var y = Level(x, 50, out _);
        Assert.DoesNotContain(y[(Rate / 2)..], v => !float.IsFinite(v));
    }

    /// <summary>
    /// A loud sound turns the gain down for itself, not for what is said half a
    /// second later, however quiet that is.
    /// </summary>
    [Theory]
    [InlineData(50f, -20.0)]
    [InlineData(100f, -20.0)]
    [InlineData(100f, -43.0)]
    public void Knock_DoesNotTurnDownTheSpeechAfterIt(float amount, double speechPeakDb)
    {
        var speech = SyntheticVoice.AtPeak(SyntheticVoice.Vowel(SyntheticVoice.A, 120, 1), speechPeakDb);
        var x = new float[2 * Rate];
        speech.CopyTo(x, Rate);
        var expected = Level(x, amount, out _);
        for (int i = 0; i < 960; i++) x[Rate / 2 + i] = 0.9f * MathF.Sin(2 * MathF.PI * 300 * i / Rate) * MathF.Sin(MathF.PI * i / 960);
        var y = Level(x, amount, out int delay);

        double change = TestSignals.RmsDb(y.AsSpan(Rate + delay, Rate / 2)) - TestSignals.RmsDb(expected.AsSpan(Rate + delay, Rate / 2));
        Assert.True(change > -1.5, $"{change:F1} dB");
    }

    /// <summary>One gain for both channels, so the stereo image stays.</summary>
    [Fact]
    public void Stereo_IsLinked()
    {
        var x = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(1), -3);
        var c = new CompressorSampleProvider(TestSignals.Stereo(n => (x[n % x.Length], 0.25f * x[n % x.Length]))) { Enabled = true };
        var y = TestSignals.ReadAll(c, x.Length);
        for (int i = 0; i + 1 < y.Length; i += 2) Assert.Equal(0.25f * y[i], y[i + 1], 6);
    }
}
