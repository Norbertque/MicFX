using MicFX.Audio;
using NAudio.Wave;
using Xunit;
using Xunit.Abstractions;

namespace MicFX.Tests;

/// <summary>
/// The noise suppression stage with both models. RNNoise needs the native
/// library, embedded from src/MicFX/native (built by CI) or a path passed as
/// -p:RnNoiseLib=... . Its tests pass trivially when it is absent, unless
/// MICFX_REQUIRE_RNNOISE=1 — CI sets that, so a missing or broken library
/// fails the release instead of being skipped.
/// </summary>
public class AiDenoiseTests
{
    private const int Rate = TestSignals.Rate;
    private const AiDenoiseEngine Dfn = AiDenoiseEngine.DeepFilterNet;
    private const AiDenoiseEngine Rnn = AiDenoiseEngine.RnNoise;

    private readonly ITestOutputHelper output;

    public AiDenoiseTests(ITestOutputHelper output) => this.output = output;

    private static bool Ready(AiDenoiseEngine engine)
    {
        bool required = engine == Dfn || Environment.GetEnvironmentVariable("MICFX_REQUIRE_RNNOISE") == "1";
        bool available = AiDenoiseSampleProvider.IsAvailable(engine);
        if (required)
            Assert.True(available, $"{engine} unavailable: {AiDenoiseSampleProvider.UnavailableReason(engine)}");
        return available;
    }

    private static AiDenoiseSampleProvider Create(AiDenoiseEngine engine, ISampleProvider source, bool enabled = true) =>
        new(source) { Engine = engine, Enabled = enabled };

    private static float Sine(long n, double hz, float amplitude) => (float)Math.Sin(2 * Math.PI * hz * n / Rate) * amplitude;

    [Fact]
    public void DeepFilterNetIsTheDefault()
    {
        using var dn = new AiDenoiseSampleProvider(TestSignals.Mono(_ => 0f));
        Assert.Equal(Dfn, dn.Engine);
        Assert.False(dn.Enabled);
        Assert.Equal(0, dn.DelaySamples);
        dn.Enabled = true;
        Assert.Equal(1440, dn.DelaySamples);
        if (!Ready(Rnn)) return;
        dn.Engine = Rnn;
        Assert.Equal(960, dn.DelaySamples);
    }

    [Fact]
    public void OnlyTakesMono() =>
        Assert.Throws<ArgumentException>(() => new AiDenoiseSampleProvider(TestSignals.Stereo(_ => (0f, 0f))));

    [Theory]
    [InlineData(Dfn)]
    [InlineData(Rnn)]
    public void Bypass_IsBitExact(AiDenoiseEngine engine)
    {
        if (!Ready(engine)) return;
        using var dn = Create(engine, TestSignals.Mono(n => Sine(n, 440, 0.5f)), enabled: false);
        var b = new float[4800];
        dn.Read(b, 0, b.Length);
        for (int i = 0; i < b.Length; i++) Assert.Equal(Sine(i, 440, 0.5f), b[i]);
    }

    [Theory]
    [InlineData(Dfn)]
    [InlineData(Rnn)]
    public void RemovesFanNoise(AiDenoiseEngine engine)
    {
        if (!Ready(engine)) return;
        var noise = TestSignals.FanNoise(Rate * 12);
        using var dn = Create(engine, TestSignals.FromArray(noise));
        var y = TestSignals.ReadAll(dn, noise.Length);
        int skip = Rate * 4;
        double delta = TestSignals.RmsDb(y.AsSpan(skip)) - TestSignals.RmsDb(noise.AsSpan(skip));
        output.WriteLine($"{engine}: {delta:F1} dB");
        Assert.True(y.All(v => !float.IsNaN(v) && Math.Abs(v) < 1.5f));
        Assert.True(delta < -20, $"fan noise only reduced {delta:F1} dB");
    }

    /// <summary>
    /// The strength blend must be exactly (1-d)·wet + d·input delayed by the
    /// model's latency. An undelayed dry path would comb-filter the voice.
    /// </summary>
    [Theory]
    [InlineData(Dfn, 24f)]
    [InlineData(Dfn, 6f)]
    [InlineData(Rnn, 24f)]
    [InlineData(Rnn, 12f)]
    [InlineData(Rnn, 6f)]
    public void StrengthBlend_IsDelayMatched(AiDenoiseEngine engine, float maxReductionDb)
    {
        if (!Ready(engine)) return;
        var rng = new Random(11);
        var input = new float[Rate * 3];
        for (int i = 0; i < input.Length; i++)
            input[i] = 0.2f * (float)Math.Sin(2 * Math.PI * 180 * i / Rate) * (float)(0.5 + 0.5 * Math.Sin(2 * Math.PI * 2 * i / Rate))
                     + 0.02f * (float)(rng.NextDouble() * 2 - 1);

        using var wetOnly = Create(engine, TestSignals.FromArray(input));
        using var blended = Create(engine, TestSignals.FromArray(input));
        blended.MaxReductionDb = maxReductionDb;
        var wet = TestSignals.ReadAll(wetOnly, input.Length);
        var mix = TestSignals.ReadAll(blended, input.Length);

        float d = MathF.Pow(10f, -maxReductionDb / 20f);
        int delay = blended.DelaySamples;
        double maxErr = 0;
        for (int i = 0; i < mix.Length; i++)
        {
            float dry = i >= delay ? input[i - delay] : 0f;
            maxErr = Math.Max(maxErr, Math.Abs(mix[i] - ((1 - d) * wet[i] + d * dry)));
        }
        Assert.True(maxErr < 1e-5, $"blend deviates by {maxErr:E2}");
    }

    /// <summary>
    /// The models' own delay: what comes through is the voice from
    /// DelaySamples ago, not a frame more or less.
    /// </summary>
    [Theory]
    [InlineData(Dfn)]
    [InlineData(Rnn)]
    public void DelayIsAsStated(AiDenoiseEngine engine)
    {
        if (!Ready(engine)) return;
        var input = TestSignals.ReadS16(TestSignals.Fixture("dfn3-input.s16"));
        using var dn = Create(engine, TestSignals.FromArray(input));
        var y = TestSignals.ReadAll(dn, input.Length);
        double best = 0;
        int bestDelay = -1;
        for (int delay = 0; delay < 2400; delay++)
        {
            double sum = 0;
            for (int i = 40000; i < 52000; i++) sum += (double)y[i + delay] * input[i];
            if (sum > best) (best, bestDelay) = (sum, delay);
        }
        Assert.Equal(dn.DelaySamples, bestDelay);
    }

    [Theory]
    [InlineData(Dfn)]
    [InlineData(Rnn)]
    public void VoiceGate_SilencesNoiseOnlyInput(AiDenoiseEngine engine)
    {
        if (!Ready(engine)) return;
        var noise = TestSignals.FanNoise(Rate * 6, seed: 5);
        using var dn = Create(engine, TestSignals.FromArray(noise));
        dn.VoiceGateEnabled = true;
        dn.MaxReductionDb = 12f;
        var y = TestSignals.ReadAll(dn, noise.Length);
        // Even with the dry path letting noise through at -12 dB, the gate
        // should hold the output at silence since nothing is speech.
        double level = TestSignals.RmsDb(y.AsSpan(Rate));
        Assert.True(level < TestSignals.RmsDb(noise.AsSpan(Rate)) - 40, $"gated output at {level:F1} dB");
    }

    /// <summary>A tone that would jump by up to its own height at a hard switch; its steepest step tells a click.</summary>
    private const float ToneHeight = 0.3f;
    private const double ToneHz = 150;
    private static readonly double ToneStep = ToneHeight * 2 * Math.PI * ToneHz / Rate;

    private static double SteepestStep(ReadOnlySpan<float> x)
    {
        double max = 0;
        for (int i = 1; i < x.Length; i++) max = Math.Max(max, Math.Abs(x[i] - x[i - 1]));
        return max;
    }

    [Theory]
    [InlineData(Dfn)]
    [InlineData(Rnn)]
    public void SwitchingOnAndOff_DoesNotClick_AndLosesNothing(AiDenoiseEngine engine)
    {
        if (!Ready(engine)) return;
        using var dn = Create(engine, TestSignals.Mono(n => Sine(n, ToneHz, ToneHeight)), enabled: false);
        var all = new List<float>();
        var block = new float[1056]; // as an odd-sized output device would ask for: not a whole number of frames
        void Play(int blocks)
        {
            for (int i = 0; i < blocks; i++)
            {
                Assert.Equal(block.Length, dn.Read(block, 0, block.Length));
                all.AddRange(block);
            }
        }

        Play(7);
        for (int round = 0; round < 3; round++)
        {
            dn.Enabled = true;
            Play(40 + 5 * round);
            dn.Enabled = false;
            Play(7);
        }
        var y = all.ToArray();
        double step = SteepestStep(y);
        output.WriteLine($"{engine}: steepest step {step:F4}, the tone's own {ToneStep:F4}");
        Assert.True(step < ToneStep + 0.004, $"a step of {step:F3}");

        // Off again: the source itself, on time, every sample of it.
        for (int i = y.Length - 5 * block.Length; i < y.Length; i++) Assert.Equal(Sine(i, ToneHz, ToneHeight), y[i]);
    }

    [Fact]
    public void ChangingTheModel_DoesNotClick()
    {
        if (!Ready(Dfn) || !Ready(Rnn)) return;
        using var dn = Create(Dfn, TestSignals.Mono(n => Sine(n, ToneHz, ToneHeight)));
        dn.MaxReductionDb = 6f; // so that a good part of the tone comes through whatever the models think of it
        var all = new List<float>();
        var block = new float[1056];
        foreach (var engine in new[] { Dfn, Rnn, Dfn, Rnn })
        {
            dn.Engine = engine;
            for (int i = 0; i < 45; i++)
            {
                dn.Read(block, 0, block.Length);
                all.AddRange(block);
            }
        }
        double step = SteepestStep(all.ToArray());
        output.WriteLine($"steepest step {step:F4}, the tone's own {ToneStep:F4}");
        Assert.True(TestSignals.RmsDb(all.ToArray().AsSpan(Rate)) > -26, "nothing to hear a click in");
        Assert.True(step < ToneStep + 0.004, $"a step of {step:F3}");
    }

    /// <summary>Switching the gate or moving the strength slider while a voice plays must not click either.</summary>
    [Fact]
    public void GateAndStrengthChanges_DoNotClick()
    {
        using var dn = Create(Dfn, TestSignals.Mono(n => Sine(n, ToneHz, ToneHeight)));
        dn.MaxReductionDb = 6f;
        var all = new List<float>();
        var block = new float[480];
        for (int i = 0; i < 200; i++)
        {
            if (i % 40 == 20) dn.VoiceGateEnabled = !dn.VoiceGateEnabled;
            if (i % 40 == 5) dn.MaxReductionDb = dn.MaxReductionDb == 6f ? 30f : 6f;
            dn.Read(block, 0, block.Length);
            all.AddRange(block);
        }
        double step = SteepestStep(all.ToArray().AsSpan(4800));
        output.WriteLine($"steepest step {step:F4}, the tone's own {ToneStep:F4}");
        Assert.True(step < ToneStep + 0.004, $"a step of {step:F3}");
    }

    [Fact]
    public void Read_DoesNotAllocate()
    {
        bool both = Ready(Rnn);
        using var dn = Create(Dfn, TestSignals.Mono(n => Sine(n, 200, 0.2f)));
        var block = new float[960];
        void Everything()
        {
            foreach (var engine in new[] { Dfn, both ? Rnn : Dfn, Dfn })
            {
                dn.Engine = engine;
                dn.VoiceGateEnabled = !dn.VoiceGateEnabled;
                dn.Enabled = true;
                for (int i = 0; i < 40; i++) dn.Read(block, 0, block.Length);
                dn.Enabled = false;
                for (int i = 0; i < 5; i++) dn.Read(block, 0, block.Length);
            }
        }
        Everything(); // creates the models
        long before = GC.GetAllocatedBytesForCurrentThread();
        Everything();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 200, $"{allocated} bytes allocated"); // the array in Everything
    }

    [Fact]
    public void AfterDispose_PassesTheSourceThrough()
    {
        var dn = Create(Dfn, TestSignals.Mono(_ => 0.25f));
        var block = new float[480];
        for (int i = 0; i < 10; i++) dn.Read(block, 0, block.Length);
        dn.Dispose();
        for (int i = 0; i < 3; i++) Assert.Equal(480, dn.Read(block, 0, block.Length));
        Assert.All(block, v => Assert.Equal(0.25f, v));
        dn.Enabled = true;
        Assert.False(dn.Enabled);
    }

    /// <summary>
    /// Optional: compares against the Python reference used for the benchmark
    /// (real speech + keyboard noise). Set MICFX_PARITY_DIR to a folder holding
    /// parity_in.f32 and parity_ref_{max,24}.f32.
    /// </summary>
    [Theory]
    [InlineData("max", 60f)]
    [InlineData("24", 24f)]
    public void RnNoiseMatchesBenchmarkedReference(string label, float maxReductionDb)
    {
        var dir = Environment.GetEnvironmentVariable("MICFX_PARITY_DIR");
        if (dir == null || !Ready(Rnn)) return;
        var input = TestSignals.ReadF32(Path.Combine(dir, "parity_in.f32"));
        var reference = TestSignals.ReadF32(Path.Combine(dir, $"parity_ref_{label}.f32"));
        using var dn = Create(Rnn, TestSignals.FromArray(input));
        dn.MaxReductionDb = maxReductionDb;
        var y = TestSignals.ReadAll(dn, reference.Length);
        double maxErr = 0;
        for (int i = 0; i < reference.Length; i++) maxErr = Math.Max(maxErr, Math.Abs(y[i] - reference[i]));
        Assert.True(maxErr < 1e-4, $"{label}: max deviation {maxErr:E2}");
    }
}
