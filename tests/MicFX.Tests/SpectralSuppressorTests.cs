using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

/// <summary>What the spectral suppressor takes for noise and what for voice. Its sound in pauses is tested in ClassicDspTests.</summary>
public class SpectralSuppressorTests
{
    private const int Rate = TestSignals.Rate;
    private const int Delay = 256; // one hop

    private static float[] Suppress(float[] x, float reductionDb = 18f) =>
        TestSignals.ReadAll(new NoiseSuppressionSampleProvider(TestSignals.FromArray(x)) { Enabled = true, ReductionDb = reductionDb }, x.Length);

    /// <summary>Level of <paramref name="part"/> in the output, relative to what went in, by projection: noise does not count.</summary>
    private static double KeptDb(float[] y, float[] part, int from, int length)
    {
        double product = 0, energy = 0;
        for (int i = from; i < from + length && i + Delay < y.Length; i++)
        {
            product += y[i + Delay] * (double)part[i];
            energy += part[i] * (double)part[i];
        }
        return 20 * Math.Log10(Math.Max(product, 1e-20) / energy);
    }

    public static TheoryData<string, float[]> WeakSounds => new()
    {
        { "i, low voice", SyntheticVoice.Vowel(SyntheticVoice.I, 110, 0.3) },
        { "i, high voice", SyntheticVoice.Vowel(SyntheticVoice.I, 220, 0.3) },
        { "u", SyntheticVoice.Vowel(SyntheticVoice.U, 130, 0.3) },
        { "m, low voice", SyntheticVoice.Nasal(110, 0.3) },
        { "m, high voice", SyntheticVoice.Nasal(220, 0.3) },
        { "s", SyntheticVoice.Hiss(0.3) },
    };

    /// <summary>
    /// Sounds that fill only a few bins, 15 dB over white noise. Averaged over
    /// all bins they hardly show, so 1.13.0 took the vowels and /m/ for a pause
    /// and cut them by the full 18 dB. (/s/ is wide enough that it passed there
    /// too at this level.)
    /// </summary>
    [Theory]
    [MemberData(nameof(WeakSounds))]
    public void SoundsInAFewBins_AreNotTakenForAPause(string name, float[] sound)
    {
        const double noiseDb = -55;
        var voice = new float[4 * Rate];
        var scaled = SyntheticVoice.AtRms(sound, noiseDb + 15);
        for (int start = Rate; start + scaled.Length < voice.Length; start += Rate) scaled.CopyTo(voice, start);
        var y = Suppress(voice.Zip(SyntheticVoice.Noise(voice.Length, noiseDb), (v, n) => v + n).ToArray());
        double kept = KeptDb(y, voice, 0, voice.Length);
        Assert.True(kept > -3, $"{name}: {kept:F1} dB");
    }

    /// <summary>
    /// A device that starts with zeros: 1.13.0 learned zero as the noise floor
    /// and let everything through for 8 to 18 s.
    /// </summary>
    [Theory]
    [InlineData(2048)]
    [InlineData(48000)]
    [InlineData(100)]
    public void ZerosAtTheStart_DoNotDisableSuppression(int zeros)
    {
        var x = SyntheticVoice.Noise(3 * Rate, -50);
        Array.Clear(x, 0, zeros);
        var y = Suppress(x);
        double cut = TestSignals.RmsDb(y.AsSpan(zeros + Rate, Rate)) - TestSignals.RmsDb(x.AsSpan(zeros + Rate, Rate));
        Assert.True(cut < -15, $"{cut:F1} dB");
    }

    /// <summary>
    /// A microphone that was muted comes back with a voice: its first frames are
    /// not the noise. They used to be cut by the full 18 dB.
    /// </summary>
    [Fact]
    public void SpeechRightAfterZeros_IsKept()
    {
        var voice = new float[Rate].Concat(SyntheticVoice.AtPeak(SyntheticVoice.Sentences(2), -12)).ToArray();
        var y = Suppress(voice);
        int start = Array.FindIndex(voice, v => MathF.Abs(v) > 0.01f);
        Assert.InRange(KeptDb(y, voice, start, Rate / 10), -1, 0.5);
        Assert.InRange(KeptDb(y, voice, start, Rate), -1, 0.5);
    }

    /// <summary>Zeros in between (a headset that mutes itself in pauses) do not make it forget the noise.</summary>
    [Fact]
    public void ZerosInBetween_KeepTheNoiseEstimate()
    {
        var x = SyntheticVoice.Noise(4 * Rate, -50);
        Array.Clear(x, 2 * Rate, Rate);
        var y = Suppress(x);
        double cut = TestSignals.RmsDb(y.AsSpan(3 * Rate + 1024, Rate / 10)) - TestSignals.RmsDb(x.AsSpan(3 * Rate + 1024, Rate / 10));
        Assert.True(cut < -15, $"{cut:F1} dB");
    }

    [Theory]
    [InlineData(20)]
    [InlineData(10)]
    public void HeldVowel_IsNotLearnedAsNoise(double snrDb)
    {
        const double noiseDb = -50;
        var voice = new float[5 * Rate];
        SyntheticVoice.AtRms(SyntheticVoice.Vowel(SyntheticVoice.A, 140, 3), noiseDb + snrDb).CopyTo(voice, Rate);
        var y = Suppress(voice.Zip(SyntheticVoice.Noise(voice.Length, noiseDb), (v, n) => v + n).ToArray());
        double start = KeptDb(y, voice, Rate + Rate / 4, Rate / 2), end = KeptDb(y, voice, 4 * Rate - Rate / 2, Rate / 2);
        Assert.True(start > -1.5, $"at the start {start:F1} dB");
        Assert.True(end > start - 0.5, $"{start:F1} dB at the start, {end:F1} dB after 3 s");
    }

    /// <summary>A fan that is switched on is learned: at once when it is a little louder, after 5 s when it could be a voice.</summary>
    [Theory]
    [InlineData(10, 1.5)]
    [InlineData(25, 6.5)]
    public void LouderNoise_IsLearned(double stepDb, double seconds)
    {
        var x = SyntheticVoice.Noise(12 * Rate, -60);
        float step = (float)Math.Pow(10, stepDb / 20);
        for (int i = 3 * Rate; i < x.Length; i++) x[i] *= step;
        var y = Suppress(x);
        int from = (int)((3 + seconds) * Rate);
        double cut = TestSignals.RmsDb(y.AsSpan(from, Rate)) - TestSignals.RmsDb(x.AsSpan(from, Rate));
        Assert.InRange(cut, -18.5, -16.5);
    }

    [Fact]
    public void OneBadSample_DoesNotStick()
    {
        var x = SyntheticVoice.Noise(3 * Rate, -50);
        x[Rate] = float.NaN;
        var y = Suppress(x);
        Assert.DoesNotContain(y[(Rate + 1024)..], v => !float.IsFinite(v));
        Assert.InRange(TestSignals.RmsDb(y.AsSpan(2 * Rate)), -69, -67);
    }
}
