using System.Diagnostics;
using MicFX.Audio;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit;
using Xunit.Abstractions;

namespace MicFX.Tests;

/// <summary>
/// The DeepFilterNet3 port against the published model. The fixtures come from
/// tools/export_dfn3.py: a synthetic voice in noise (the model keeps the vowel
/// from 0.68 to 1.15 s) and a loud hiss, and what the original graphs make of
/// it with and without the loud-voice safeguard.
/// </summary>
public class DeepFilterNetTests
{
    private const int Frame = DeepFilterNet.FrameSize;
    private const int VowelStart = 36000, VowelEnd = 52800;

    private readonly ITestOutputHelper output;

    public DeepFilterNetTests(ITestOutputHelper output) => this.output = output;

    private static float[] Input => TestSignals.ReadS16(TestSignals.Fixture("dfn3-input.s16"));

    /// <summary>Runs a signal through and returns the result aligned with it.</summary>
    private static float[] Run(DeepFilterNet model, float[] x)
    {
        var y = new float[x.Length + DeepFilterNet.DelaySamples + Frame];
        var frame = new float[Frame];
        for (int i = 0; i + Frame <= y.Length; i += Frame)
        {
            Array.Clear(frame);
            if (i < x.Length) x.AsSpan(i, Math.Min(Frame, x.Length - i)).CopyTo(frame);
            model.Process(frame, frame);
            frame.CopyTo(y, i);
        }
        return y.AsSpan(DeepFilterNet.DelaySamples, x.Length).ToArray();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MatchesThePublishedModel(bool portable, bool keepLoudVoice)
    {
        var model = new DeepFilterNet(portable) { KeepVoice = keepLoudVoice };
        var expected = TestSignals.ReadS16(TestSignals.Fixture(keepLoudVoice ? "dfn3-loud.s16" : "dfn3-model.s16"));
        double difference = TestSignals.DifferenceDb(Run(model, Input), expected);
        output.WriteLine($"difference {difference:F1} dB");
        Assert.True(difference < -60, $"differs by {difference:F1} dB");
    }

    [Fact]
    public void PortableKernelsMatchAvx2()
    {
        if (!DeepFilterNetKernels.HasAvx2) return;
        double difference = TestSignals.DifferenceDb(Run(new DeepFilterNet(portable: true), Input), Run(new DeepFilterNet(), Input));
        output.WriteLine($"whole model {difference:F1} dB");
        Assert.True(difference < -100, $"differs by {difference:F1} dB");

        var rng = new Random(4);
        AlignedBuffer Random(int n)
        {
            var b = new AlignedBuffer(n);
            foreach (ref float v in b.Span) v = (float)(rng.NextDouble() - 0.5);
            return b;
        }
        foreach (var (rows, cols) in new[] { (64, 3), (64, 512), (32, 16), (32, 64), (16, 10), (16, 96) })
        {
            AlignedBuffer w = Random(rows * cols), x = Random(cols), a = Random(rows), b = new(rows);
            a.Span.CopyTo(b.Span);
            DeepFilterNetKernels.AddMatVec(true, ref w.At(0), ref x.At(0), cols, ref a.At(0), rows);
            DeepFilterNetKernels.AddMatVec(false, ref w.At(0), ref x.At(0), cols, ref b.At(0), rows);
            for (int i = 0; i < rows; i++) Assert.Equal(a.Span[i], b.Span[i], 1e-5f);
        }

        AlignedBuffer weights = Random(2048), channels = Random(64), sums = new(80), sums2 = new(80);
        for (int col = 0; col < 64; col++) weights.Span.Slice(col * 32 + 25, 7).Clear();
        for (int n = 0; n < 8; n++)
        {
            DeepFilterNetKernels.AddFrameToSums(true, ref weights.At(0), ref channels.At(0), ref sums.At(0));
            DeepFilterNetKernels.AddFrameToSums(false, ref weights.At(0), ref channels.At(0), ref sums2.At(0));
        }
        for (int i = 0; i < 80; i++) Assert.Equal(sums.Span[i], sums2.Span[i], 1e-5f);
        Assert.All(sums.Span.Slice(32, 8).ToArray(), v => Assert.Equal(0f, v));
    }

    /// <summary>
    /// Optional: the network frame by frame against the original graphs in ONNX
    /// Runtime. Set MICFX_DFN3_DIR to the folder with enc.onnx, erb_dec.onnx and
    /// df_dec.onnx from DeepFilterNet3_onnx.tar.gz. The mask, filter taps and SNR
    /// differ by -55, -62 and -60 dB, which is the half-precision weights:
    /// against graphs with weights rounded the same way it is -92, -81 and -86 dB.
    /// </summary>
    [Fact]
    public void NetworkMatchesTheOnnxGraphs()
    {
        var dir = Environment.GetEnvironmentVariable("MICFX_DFN3_DIR");
        if (dir == null) return;

        // The features of the fixture, and what the port makes of them.
        var input = Input;
        int frames = input.Length / Frame;
        var bands = new DenseTensor<float>(new[] { 1, 1, frames, 32 });
        var spec = new DenseTensor<float>(new[] { 1, 2, frames, 96 });
        var results = new Dictionary<bool, (float[] Mask, float[] Taps, float[] Snr)>();
        foreach (bool portable in new[] { false, true })
        {
            var model = new DeepFilterNet(portable);
            var y = new float[Frame];
            var mask = new List<float>();
            var taps = new List<float>();
            var snr = new List<float>();
            for (int t = 0; t < frames; t++)
            {
                model.Process(input.AsSpan(t * Frame, Frame), y);
                model.BandFeatures.CopyTo(bands.Buffer.Span[(t * 32)..]);
                model.ReFeatures.CopyTo(spec.Buffer.Span[(t * 96)..]);
                model.ImFeatures.CopyTo(spec.Buffer.Span[((frames + t) * 96)..]);
                mask.AddRange(model.Network.Mask);
                taps.AddRange(model.Network.Coefficients);
                snr.Add(model.LocalSnrDb);
            }
            results[portable] = (mask.ToArray(), taps.ToArray(), snr.ToArray());
        }

        using var enc = new InferenceSession(Path.Combine(dir, "enc.onnx"));
        using var erbDec = new InferenceSession(Path.Combine(dir, "erb_dec.onnx"));
        using var dfDec = new InferenceSession(Path.Combine(dir, "df_dec.onnx"));
        using var e = enc.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("feat_erb", bands), NamedOnnxValue.CreateFromTensor("feat_spec", spec)
        });
        DisposableNamedOnnxValue Of(string name) => e.First(v => v.Name == name);
        using var m = erbDec.Run(new[] { "emb", "e3", "e2", "e1", "e0" }
            .Select(n => NamedOnnxValue.CreateFromTensor(n, Of(n).AsTensor<float>())).ToArray());
        using var d = dfDec.Run(new[] { "emb", "c0" }
            .Select(n => NamedOnnxValue.CreateFromTensor(n, Of(n).AsTensor<float>())).ToArray());
        foreach (var (portable, got) in results)
            foreach (var (name, x, reference) in new[]
            {
                ("mask", got.Mask, m.First().AsTensor<float>().ToArray()),
                ("taps", got.Taps, d.First(v => v.Name == "coefs").AsTensor<float>().ToArray()),
                ("snr", got.Snr, Of("lsnr").AsTensor<float>().ToArray())
            })
            {
                double difference = TestSignals.DifferenceDb(x, reference);
                output.WriteLine($"portable {portable}: {name} {difference:F1} dB");
                Assert.True(difference < -50, $"{name} differs by {difference:F1} dB");
            }
    }

    [Fact]
    public void Fft_MatchesTheDefinition()
    {
        var rng = new Random(2);
        var x = new float[RealFft960.Size];
        for (int i = 0; i < x.Length; i++) x[i] = (float)(rng.NextDouble() - 0.5);
        var fft = new RealFft960();
        float[] re = new float[RealFft960.Bins], im = new float[RealFft960.Bins];
        fft.Forward(x, re, im);
        for (int k = 0; k < re.Length; k++)
        {
            double sumRe = 0, sumIm = 0;
            for (int n = 0; n < x.Length; n++)
            {
                sumRe += x[n] * Math.Cos(2 * Math.PI * k * n / x.Length);
                sumIm -= x[n] * Math.Sin(2 * Math.PI * k * n / x.Length);
            }
            Assert.Equal(sumRe, re[k], 1e-4);
            Assert.Equal(sumIm, im[k], 1e-4);
        }
        var back = new float[x.Length];
        fft.Inverse(re, im, back);
        for (int i = 0; i < x.Length; i++) Assert.Equal(x[i], back[i] / x.Length, 1e-6);
    }

    /// <summary>
    /// The official real-time code divides 0 by 0 here and stays silent for
    /// good; state decaying into denormal numbers would make it crawl.
    /// </summary>
    [Fact]
    public void ThreeMinutesOfDigitalSilence_ThenSpeech()
    {
        using var denoiser = new DeepFilterNetDenoiser();
        var input = Input;
        var frame = new float[Frame];
        // Best of many blocks of 10 frames: other work on the machine only ever adds time.
        double BlockMs(int blocks, Action<int> fill)
        {
            double best = double.MaxValue;
            for (int b = 0; b < blocks; b++)
            {
                long start = Stopwatch.GetTimestamp();
                for (int n = 0; n < 10; n++)
                {
                    fill(b * 10 + n);
                    denoiser.Process(frame, frame);
                    foreach (float v in frame) Assert.True(float.IsFinite(v));
                }
                best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 10);
            }
            return best;
        }

        double busy = BlockMs(17, n => input.AsSpan(n * Frame, Frame).CopyTo(frame));
        double silent = double.MaxValue;
        for (int half = 0; half < 6; half++) silent = BlockMs(300, _ => Array.Clear(frame)); // the last half minute counts
        output.WriteLine($"ms per frame: {busy:F3} busy, {silent:F3} after 3 minutes of silence");
        Assert.True(silent < 2.5 * busy, $"{silent:F3} ms per frame in silence, {busy:F3} before");

        var y = new float[input.Length + 2 * Frame];
        BlockMs(17, n =>
        {
            if (n > 0) frame.CopyTo(y, (n - 1) * Frame);
            input.AsSpan(n * Frame, Frame).CopyTo(frame);
        });
        double change = VowelLevel(y, denoiser.DelaySamples) - VowelLevel(input, 0);
        Assert.True(Math.Abs(change) < 1, $"the vowel changed by {change:F1} dB");
    }

    private static double VowelLevel(float[] x, int delay) =>
        TestSignals.RmsDb(x.AsSpan(VowelStart + delay, VowelEnd - VowelStart));

    [Fact]
    public void Reset_LeavesNothingBehind()
    {
        using var denoiser = new DeepFilterNetDenoiser();
        using var fresh = new DeepFilterNetDenoiser();
        var input = Input;
        float[] a = new float[Frame], b = new float[Frame];
        for (int i = 0; i + Frame <= VowelEnd; i += Frame) denoiser.Process(input.AsSpan(i, Frame), a);

        // In the middle of the vowel: the lookahead is full of speech.
        denoiser.Reset();
        Array.Clear(a);
        for (int n = 0; n < 10; n++)
        {
            denoiser.Process(new float[Frame], a);
            Assert.All(a, v => Assert.Equal(0f, v));
        }
        denoiser.Reset();
        for (int i = 0; i + Frame <= input.Length; i += Frame)
        {
            float score = denoiser.Process(input.AsSpan(i, Frame), a);
            Assert.Equal(fresh.Process(input.AsSpan(i, Frame), b), score);
            Assert.Equal(b, a);
        }
    }

    /// <summary>
    /// The model alone mutes a voice at these levels; with the gain around it
    /// the voice stays. (The synthetic vowel is harder for the model than real
    /// speech, which changes by 0.4 dB at most down to -60 dBFS.)
    /// </summary>
    [Theory]
    [InlineData(-50)]
    [InlineData(-55)]
    public void QuietVoiceSurvives(double levelDb)
    {
        var quiet = Input;
        float scale = (float)Math.Pow(10, (levelDb - VowelLevel(quiet, 0)) / 20);
        for (int i = 0; i < quiet.Length; i++) quiet[i] *= scale;

        double raw = VowelLevel(Run(new DeepFilterNet(), quiet), 0) - levelDb;
        using var denoiser = new DeepFilterNetDenoiser();
        var y = new float[quiet.Length];
        for (int i = 0; i + Frame <= y.Length; i += Frame) denoiser.Process(quiet.AsSpan(i, Frame), y.AsSpan(i, Frame));
        double change = VowelLevel(y, denoiser.DelaySamples) - levelDb;
        output.WriteLine($"{levelDb} dBFS: model alone {raw:F1} dB, with the gain {change:F1} dB");
        Assert.True(raw < -40, $"the model alone changed it by only {raw:F1} dB; this test no longer shows anything");
        Assert.True(Math.Abs(change) < 2, $"the vowel changed by {change:F1} dB");
    }

    /// <summary>
    /// A wrong gain at the start costs voice for many seconds afterwards, so
    /// the first sound has to set it, whatever silence came before.
    /// </summary>
    [Theory]
    [InlineData(-14, -12f)]   // to -33 dBFS it would be -19, but -12 is the lowest gain
    [InlineData(-30, -3f)]
    [InlineData(-50, 17f)]
    [InlineData(-70, 24f)]    // 37, but 24 is the highest for an unknown talker
    public void TheFirstSoundSetsTheGain(double noiseDb, float gainDb)
    {
        using var denoiser = new DeepFilterNetDenoiser();
        var random = new Random(3);
        float[] silence = new float[Frame], noise = new float[Frame], y = new float[Frame];
        for (int n = 0; n < 20; n++) denoiser.Process(silence, y);
        Assert.Equal(0f, denoiser.GainDb);
        foreach (float broken in new[] { float.NaN, float.PositiveInfinity })
        {
            Array.Fill(noise, broken);
            denoiser.Process(noise, y);
            Assert.Equal(0f, denoiser.GainDb);
        }

        double amplitude = Math.Sqrt(3) * Math.Pow(10, noiseDb / 20);   // of uniform noise with this RMS
        for (int n = 0; n < 5; n++)
        {
            for (int i = 0; i < Frame; i++) noise[i] = (float)(amplitude * (2 * random.NextDouble() - 1));
            denoiser.Process(noise, y);
            Assert.All(y, v => Assert.True(float.IsFinite(v)));
        }
        Assert.InRange(denoiser.GainDb, gainDb - 0.7f, gainDb + 0.7f);
    }

    /// <summary>
    /// A desk knock at the moment the mic is switched on kept the gain at its
    /// lowest for 5 s, and a quiet voice after it was gone for as long.
    /// </summary>
    [Fact]
    public void AKnockAtTheStart_IsForgottenWithinASecond()
    {
        using var denoiser = new DeepFilterNetDenoiser();
        var random = new Random(3);
        float[] x = new float[Frame], y = new float[Frame];
        for (int n = 0; n < 105; n++)
        {
            for (int i = 0; i < Frame; i++)
                x[i] = n < 5 ? 0.7f * MathF.Sin(2 * MathF.PI * 200 * i / 48000f) : 0.001f * (random.NextSingle() - 0.5f);
            denoiser.Process(x, y);
            if (n == 4) Assert.Equal(-12f, denoiser.GainDb, 1);
        }
        Assert.InRange(denoiser.GainDb, 20f, 24f);
    }

    /// <summary>
    /// The gain in front of the model may move while somebody speaks. What the
    /// network gets to see must stay the same once no window covers the change.
    /// </summary>
    [Fact]
    public void AGainChangeDoesNotDisturbTheModel()
    {
        var input = Input;
        const int Change = 60;
        const float Gain = 4f;
        for (int i = 0; i < input.Length; i++) input[i] *= 3f;   // well above the fixed floor of the features
        DeepFilterNet steady = new(), told = new(), untold = new();
        float[] frame = new float[Frame], louder = new float[Frame], y = new float[Frame];
        float worstTold = 0f, worstUntold = 0f;
        for (int n = 0; (n + 1) * Frame <= VowelEnd; n++)
        {
            input.AsSpan(n * Frame, Frame).CopyTo(frame);
            for (int i = 0; i < Frame; i++) louder[i] = n < Change ? frame[i] : frame[i] * Gain;
            steady.Process(frame, y);
            told.Process(louder, y, n < Change ? 0f : 20f * MathF.Log10(Gain));
            untold.Process(louder, y);
            if (n < Change + 1) continue;
            worstTold = MathF.Max(worstTold, FeatureDifference(steady, told));
            worstUntold = MathF.Max(worstUntold, FeatureDifference(steady, untold));
        }
        output.WriteLine($"largest change of a feature: {worstTold:F4}, without telling the model {worstUntold:F4}");
        Assert.True(worstTold < 0.01f, $"a feature changed by {worstTold:F4}");
        Assert.True(worstUntold > 0.2f, $"only {worstUntold:F4} without telling it; this test no longer shows anything");
    }

    private static float FeatureDifference(DeepFilterNet a, DeepFilterNet b)
    {
        float worst = 0f;
        for (int i = 0; i < a.BandFeatures.Length; i++) worst = MathF.Max(worst, MathF.Abs(a.BandFeatures[i] - b.BandFeatures[i]));
        return worst;
    }

    [Fact]
    public void BrokenInputDoesNotStick()
    {
        var model = new DeepFilterNet();
        var frame = new float[Frame];
        Array.Fill(frame, float.NaN);
        frame[7] = float.PositiveInfinity;
        model.Process(frame, frame);
        Assert.All(frame, v => Assert.True(float.IsFinite(v)));
        double difference = TestSignals.DifferenceDb(Run(model, Input), Run(new DeepFilterNet(), Input));
        Assert.True(difference < -20, $"differs by {difference:F1} dB");

        // The same for everything around the model.
        using var broken = new DeepFilterNetDenoiser();
        Array.Fill(frame, float.NaN);
        frame[7] = float.PositiveInfinity;
        broken.Process(frame, frame);
        float score = 0f;
        for (int i = 0; i + Frame <= VowelEnd; i += Frame)
        {
            score = broken.Process(Input.AsSpan(i, Frame), frame);
            Assert.All(frame, v => Assert.True(float.IsFinite(v)));
        }
        Assert.InRange(score, 0.4f, 1f);
    }

    [Fact]
    public void DamagedWeightFileIsRejected()
    {
        using var resource = typeof(DeepFilterNet).Assembly.GetManifestResourceStream("MicFX.dfn3.bin")!;
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        byte[] intact = copy.ToArray();
        _ = new DeepFilterNetWeights(new MemoryStream(intact));

        Assert.Throws<EndOfStreamException>(() => new DeepFilterNetWeights(new MemoryStream(intact[..^100])));
        foreach (int position in new[] { 0, 4, 8, 14 }) // magic, version, count, first name
        {
            var damaged = (byte[])intact.Clone();
            damaged[position] ^= 1;
            Assert.Throws<InvalidDataException>(() => new DeepFilterNetWeights(new MemoryStream(damaged)));
        }
    }
}
