using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

public class LoudnessGuardTests
{
    private const int Rate = TestSignals.Rate;

    // What the soundboard's loudness measurement calls a stereo sine of 1 kHz and amplitude a: 20 log10(a).
    private static float Sine(long n) => (float)Math.Sin(2 * Math.PI * 1000 * n / Rate);

    private static float Amplitude(double lufs) => (float)Math.Pow(10, lufs / 20);

    private static double Loudness(float[] stereo, int fromFrame, int toFrame)
    {
        var meter = new LoudnessMeter();
        var part = stereo[(2 * fromFrame)..(2 * toFrame)];
        meter.Add(part, part.Length);
        return meter.IntegratedLufs() ?? -99;
    }

    private static float[] Play(Func<long, float> mono, double seconds, out LoudnessGuardSampleProvider guard)
    {
        guard = new LoudnessGuardSampleProvider(TestSignals.Stereo(n => (mono(n), mono(n))));
        return TestSignals.ReadAll(guard, (int)(seconds * Rate) * 2);
    }

    [Fact]
    public void BelowTheLimit_NothingChanges()
    {
        float a = Amplitude(LoudnessGuardSampleProvider.LimitLufs - 0.3);
        var y = Play(n => a * Sine(n), 3, out var guard);
        for (int i = 0; i < y.Length; i++)
            if (y[i] != a * Sine(i / 2)) Assert.Fail($"sample {i} changed");
        Assert.Equal(0f, guard.ConsumeMaxExcessDb());
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(20)]
    public void AboveTheLimit_IsHeldAtTheLimit(double over)
    {
        float a = Amplitude(LoudnessGuardSampleProvider.LimitLufs + over);
        var y = Play(n => a * Sine(n), 3, out var guard);
        Assert.Equal(LoudnessGuardSampleProvider.LimitLufs, Loudness(y, Rate, 3 * Rate), 0.1);
        Assert.Equal(over, guard.ConsumeMaxExcessDb(), 0.1);
        Assert.Equal(0f, guard.ConsumeMaxExcessDb()); // asked twice: nothing new

        // Most of it is gone after a tenth of a second.
        Assert.True(Loudness(y, Rate / 10, Rate / 5) < LoudnessGuardSampleProvider.LimitLufs + Math.Min(over, 3) + 0.5);
    }

    [Fact]
    public void AfterTheLoudPart_TheGainComesBackSlowly_AndCompletely()
    {
        float loud = Amplitude(LoudnessGuardSampleProvider.LimitLufs + 8), quiet = Amplitude(-30);
        var y = Play(n => (n < Rate ? loud : quiet) * Sine(n), 5, out _);
        double Gain(double at) => Loudness(y, (int)(at * Rate), (int)((at + 0.1) * Rate)) + 30;
        Assert.InRange(Gain(1.1), -8.1, -6.5);
        Assert.InRange(Gain(2.0), -5.5, -3.0);
        for (int i = (int)(3.6 * Rate) * 2; i < y.Length; i++)
            if (y[i] != quiet * Sine(i / 2)) Assert.Fail($"still turned down at {i / 2.0 / Rate:0.00} s");
    }

    [Fact]
    public void TheGainMovesWithoutClicks()
    {
        // A constant shows the gain itself. K-weighting does not hear it, so a tone comes with it.
        float a = Amplitude(LoudnessGuardSampleProvider.LimitLufs + 15);
        var y = Play(n => 0.5f + (n < Rate ? a : 0f) * Sine(n), 5, out _);
        int period = Rate / 1000;
        double Mean(int frame)
        {
            double sum = 0;
            for (int i = 0; i < period; i++) sum += y[2 * (frame + i)];
            return sum / period;
        }
        double before = Mean(0), steepest = 0;
        for (int frame = period; frame + period <= y.Length / 2; frame += period)
        {
            if (Math.Abs(frame - Rate) < 2 * period) { before = Mean(frame + period); continue; } // the tone itself stops here
            double now = Mean(frame);
            steepest = Math.Max(steepest, Math.Abs(now - before));
            before = now;
        }
        Assert.True(steepest < 0.5 * 0.1, $"the gain moved by {steepest / 0.5:0.00} within 1 ms");
    }

    [Fact]
    public void BothSidesGetTheSameGain()
    {
        var guard = new LoudnessGuardSampleProvider(TestSignals.Stereo(n => (2f * Sine(n), 0.25f * Sine(n))));
        var y = TestSignals.ReadAll(guard, Rate * 2);
        for (int i = 0; i < y.Length; i += 2)
            Assert.Equal(y[i] / 8, y[i + 1], 1e-6f);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(1e30f)]
    public void OneBrokenSample_DoesNotMuteTheRestForLong(float broken)
    {
        float a = Amplitude(-20);
        var y = Play(n => n == 1000 ? broken : a * Sine(n), 10, out _);
        for (int i = y.Length - 2 * Rate; i < y.Length; i++)
            if (y[i] != a * Sine(i / 2)) Assert.Fail($"sample {i}: {y[i]}");
    }

    [Fact]
    public void BlockSizeDoesNotMatter()
    {
        float a = Amplitude(LoudnessGuardSampleProvider.LimitLufs + 9);
        var whole = Play(n => a * Sine(n), 1, out _);
        var guard = new LoudnessGuardSampleProvider(TestSignals.Stereo(n => (a * Sine(n), a * Sine(n))));
        var y = new float[whole.Length];
        for (int at = 0, k = 0; at < y.Length; k++)
        {
            int size = Math.Min(2 * (1 + k * 37 % 700), y.Length - at);
            at += guard.Read(y, at, size);
        }
        Assert.Equal(whole, y);
    }

    /// <summary>The voice at 100% from a mic that brings it in at the given loudness; dB over the limit.</summary>
    private static float ExcessOfAVoice(double micLufs, float leveler)
    {
        var voice = SyntheticVoice.Sentences(3);
        var stereo = voice.SelectMany(v => new[] { v, v }).ToArray();
        float gain = Amplitude(micLufs - Loudness(stereo, 0, voice.Length));
        var stage = new CompressorSampleProvider(TestSignals.FromArray(voice.Select(v => v * gain).ToArray())) { Enabled = leveler > 0 };
        stage.SetAmount(leveler);
        var levelled = TestSignals.ReadAll(stage, voice.Length);
        Play(n => levelled[n], (double)voice.Length / Rate, out var guard);
        return guard.ConsumeMaxExcessDb();
    }

    /// <summary>What the limit is chosen for.</summary>
    [Theory]
    [InlineData(-32)]
    [InlineData(-26)]
    [InlineData(-20)]
    public void AVoiceWithTheLevelerAtItsMaximum_IsLeftAlone(double micLufs) => Assert.Equal(0f, ExcessOfAVoice(micLufs, 100));

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public void AShout_IsNot(float leveler) => Assert.True(ExcessOfAVoice(0, leveler) > 1f);
}
