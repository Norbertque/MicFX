using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

/// <summary>The capture buffer between two clocks (BufferedResamplingSampleProvider).</summary>
public class BufferedResamplingTests
{
    private const int OutputRate = 48000;

    /// <summary>
    /// A microphone and an output device on two clocks. Both work in chunks of
    /// 10 ms that arrive up to <see cref="JitterMs"/> late. The microphone hears
    /// a sine.
    /// </summary>
    private sealed class Devices
    {
        private readonly BufferedWaveProvider buffer;
        private readonly Random rng = new(1);
        private readonly int inputRate;
        private readonly double inputPeriod;   // ms on the output's clock
        private readonly int inputChunk;
        private readonly float[] block = new float[OutputRate / 100];
        private long written, read;
        private double nextWrite, nextRead;

        public BufferedResamplingSampleProvider Provider { get; }
        public Func<long, double> Signal { get; set; }
        public double JitterMs { get; set; } = 4;
        public bool MicStalled { get; set; }
        public bool OutputStalled { get; set; }
        public double Now { get; private set; }
        public int BufferedFrames => buffer.BufferedBytes / 4;

        /// <summary>Everything the output device received.</summary>
        public List<float> Played { get; } = new();

        public Devices(int targetMs, double ppm, int inputRate = 48000, double hz = 1000)
        {
            this.inputRate = inputRate;
            inputChunk = inputRate / 100;
            inputPeriod = 10 / (1 + ppm * 1e-6);
            buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(inputRate, 1))
            {
                BufferDuration = TimeSpan.FromSeconds(2),
                DiscardOnBufferOverflow = true
            };
            Provider = new BufferedResamplingSampleProvider(buffer, OutputRate, targetMs);
            Signal = n => 0.5 * Math.Sin(2 * Math.PI * hz * n / inputRate);
        }

        public void Run(double seconds, Action? afterEachRead = null)
        {
            double end = Now + seconds * 1000;
            var bytes = new byte[inputChunk * 4];
            while (true)
            {
                double writeAt = nextWrite, readAt = nextRead;
                if (Math.Min(writeAt, readAt) >= end) break;
                if (writeAt <= readAt)
                {
                    Now = writeAt;
                    // While the capture thread hangs, the driver keeps the chunks and hands them over afterwards.
                    if (!MicStalled)
                    {
                        long due = (long)(Now / inputPeriod + 0.5);
                        for (; written <= due; written++)
                        {
                            for (int i = 0; i < inputChunk; i++)
                                BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), (float)Signal(written * inputChunk + i));
                            buffer.AddSamples(bytes, 0, bytes.Length);
                        }
                    }
                    nextWrite = (Math.Floor(Now / inputPeriod + 0.5) + 1) * inputPeriod + (JitterMs * rng.NextDouble());
                }
                else
                {
                    Now = readAt;
                    if (!OutputStalled)
                    {
                        Array.Fill(block, float.NaN);
                        Assert.Equal(block.Length, Provider.Read(block, 0, block.Length));
                        Played.AddRange(block);
                        afterEachRead?.Invoke();
                    }
                    read++;
                    nextRead = read * 10 + 5 + JitterMs * rng.NextDouble();
                }
            }
            Now = end;
        }
    }

    /// <summary>
    /// How far y is from being one continuous sine, per sample: for a sine of
    /// frequency w, y[n] - 2 cos(w) y[n-1] + y[n-2] is zero, and a jump in level or
    /// phase shows up at full height. A ratio 0.1% off gives 0.00002.
    /// </summary>
    private static double LargestJump(IReadOnlyList<float> y, int from, int to, double hz = 1000)
    {
        double c = 2 * Math.Cos(2 * Math.PI * hz / OutputRate), largest = 0;
        for (int i = from + 2; i < to; i++) largest = Math.Max(largest, Math.Abs(y[i] - c * y[i - 1] + y[i - 2]));
        return largest;
    }

    private static double LargestStep(IReadOnlyList<float> y, int from, int to)
    {
        double largest = 0;
        for (int i = from + 1; i < to; i++) largest = Math.Max(largest, Math.Abs(y[i] - y[i - 1]));
        return largest;
    }

    private const double SineStep = 0.5 * 2 * Math.PI * 1000 / OutputRate; // the sine's own largest step

    [Theory]
    [InlineData(200, 48000, 4)]
    [InlineData(-200, 48000, 4)]
    [InlineData(-200, 48000, 0.5)]
    [InlineData(200, 44100, 4)]
    [InlineData(-200, 44100, 4)]
    [InlineData(-20, 16000, 1)]
    public void TenMinutesOnTwoClocks_WithoutGapOrJump(double ppm, int inputRate, double jitterMs)
    {
        const int targetMs = 10;
        var d = new Devices(targetMs, ppm, inputRate) { JitterMs = jitterMs };
        double most = 0, least = double.MaxValue, mostAdjustment = 0, adjustment = 0;
        int reads = 0;
        d.Run(600, () =>
        {
            double ms = d.BufferedFrames * 1000.0 / inputRate;
            mostAdjustment = Math.Max(mostAdjustment, Math.Abs(d.Provider.AdjustmentPpm));
            if (d.Now > 1000)
            {
                most = Math.Max(most, ms);
                least = Math.Min(least, ms);
            }
            if (d.Now > 300_000)
            {
                adjustment += d.Provider.AdjustmentPpm;
                reads++;
            }
        });

        Assert.Equal(0, d.Provider.Underruns);
        Assert.Equal(0, d.Provider.Corrections);
        Assert.True(LargestJump(d.Played, OutputRate / 2, d.Played.Count) < 1e-3);
        Assert.True(mostAdjustment <= 1000);
        // Read right after a read: the target is the worst case, on top of it
        // come one read of slide, one chunk and the jitter.
        Assert.InRange(least, targetMs - 4, targetMs + 10);
        Assert.InRange(most, targetMs, targetMs + 10 + 10 + 2 * jitterMs + 3);
        Assert.InRange(adjustment / reads, ppm - 25, ppm + 25);
    }

    [Fact]
    public void BacklogFromBeforeTheStart_IsDropped()
    {
        var d = new Devices(10, 0) { OutputStalled = true };
        d.Run(0.4); // the output takes 400 ms to open
        Assert.True(d.BufferedFrames > 0.35 * OutputRate);
        d.OutputStalled = false;
        d.Run(0.05);
        Assert.True(d.BufferedFrames < 0.04 * OutputRate, $"{d.BufferedFrames} frames left");
        Assert.True(TestSignals.RmsDb(d.Played.Skip(960).ToArray()) > -10);
        Assert.True(LargestStep(d.Played, 0, d.Played.Count) < 1.1 * SineStep);
    }

    [Theory]
    [InlineData(35)]   // the capture thread was held up
    [InlineData(300)]
    [InlineData(1500)]
    public void MicrophoneStall_FadesOutAndIn(int stallMs)
    {
        var d = new Devices(10, 0);
        d.Run(3);
        d.MicStalled = true;
        d.Run(stallMs / 1000.0);
        d.MicStalled = false;
        d.Run(3);

        Assert.Equal(1, d.Provider.Underruns);
        Assert.Equal(0, d.Provider.Corrections);
        Assert.True(LargestStep(d.Played, 0, d.Played.Count) < 1.1 * SineStep, "a step in the output");
        Assert.True(d.BufferedFrames < 0.04 * OutputRate, "the backlog stayed");
        // Silent for the stall and the prefill, not much longer.
        int silent = d.Played.Skip(OutputRate).Count(v => v == 0f);
        Assert.InRange(silent * 1000 / OutputRate, stallMs - 35, stallMs + 35);
        Assert.True(LargestJump(d.Played, d.Played.Count - OutputRate * 2, d.Played.Count) < 1e-3);
    }

    [Fact]
    public void OutputStall_SkipsTheBacklogWithACrossfade()
    {
        // 990 Hz, so that the two ends of the crossfade do not happen to be in phase.
        var d = new Devices(10, 0, hz: 990);
        d.Run(3);
        d.OutputStalled = true;
        d.Run(0.2037);
        d.OutputStalled = false;
        int resumed = d.Played.Count;
        d.Run(3);

        Assert.Equal(0, d.Provider.Underruns);
        Assert.Equal(1, d.Provider.Corrections);
        Assert.True(d.BufferedFrames < 0.04 * OutputRate, $"{d.BufferedFrames} frames left");
        Assert.True(LargestStep(d.Played, 0, d.Played.Count) < 1.1 * SineStep, "a step in the output");
        Assert.True(LargestJump(d.Played, 48000, d.Played.Count, 990) < 0.01, "a click in the output");
        Assert.DoesNotContain(0f, d.Played.Skip(resumed).Take(OutputRate * 2).Where((_, i) => i % 7 == 0));
    }

    [Fact]
    public void RepeatedUnderruns_RaiseTheTarget_AndThenStop()
    {
        // Every second a chunk comes 25 ms late.
        var d = new Devices(5, 0) { JitterMs = 1 };
        d.Run(1);
        int underrunsLate = 0;
        for (int second = 0; second < 60; second++)
        {
            int before = d.Provider.Underruns;
            d.MicStalled = true;
            d.Run(0.025);
            d.MicStalled = false;
            d.Run(0.975);
            if (second >= 40) underrunsLate += d.Provider.Underruns - before;
        }
        Assert.InRange(d.Provider.TargetMs, 10, 35);
        Assert.True(d.Provider.Underruns > 1);
        Assert.Equal(0, underrunsLate);
    }

    /// <summary>Two gaps are enough to know that this computer has such delays, even when they are rare.</summary>
    [Fact]
    public void RareLateChunks_StopLeavingGaps()
    {
        var d = new Devices(15, 0) { JitterMs = 1 };
        d.Run(1);
        for (int minute = 0; minute < 6; minute++)
        {
            d.MicStalled = true;
            d.Run(0.035);
            d.MicStalled = false;
            d.Run(70);
        }
        Assert.InRange(d.Provider.Underruns, 1, 2);
    }

    /// <summary>
    /// WasapiOut asks for its whole buffer, five blocks, before it starts, and
    /// the stages in between fetch it in pieces. Playing must not start in the
    /// middle of that with too little left for the rest.
    /// </summary>
    [Theory]
    [InlineData(60, 480)]
    [InlineData(150, 480)]
    [InlineData(60, 256)]
    [InlineData(150, 256)]
    [InlineData(40, 256)]
    public void Start_HasNoGap_WhenTheBlockIsReadInPieces(int recordedMs, int piece)
    {
        var buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(OutputRate, 1));
        var microphone = new BufferedResamplingSampleProvider(buffer, OutputRate, 15);
        var output = new RealtimeThreadSampleProvider(new InPieces(microphone, piece), microphone);
        var chunk = new byte[OutputRate / 100 * 4];
        for (int i = 0; i < chunk.Length; i += 4) BitConverter.TryWriteBytes(chunk.AsSpan(i), 0.5f);

        for (int ms = 0; ms < recordedMs; ms += 10) buffer.AddSamples(chunk, 0, chunk.Length);
        var played = new float[OutputRate];
        int at = output.Read(played, 0, OutputRate / 20);
        while (at < played.Length)
        {
            buffer.AddSamples(chunk, 0, chunk.Length);
            at += output.Read(played, at, OutputRate / 100);
        }

        Assert.Equal(0, microphone.Underruns);
        int start = Array.FindIndex(played, v => v != 0);
        Assert.InRange(start, 0, OutputRate / 10);
        Assert.DoesNotContain(0f, played[start..]);
    }

    /// <summary>Like the noise suppression: reads in steps of its own and keeps the rest.</summary>
    private sealed class InPieces : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly float[] piece;
        private int left;

        public InPieces(ISampleProvider source, int size) => (this.source, piece) = (source, new float[size]);
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++, left--)
            {
                if (left == 0) left = source.Read(piece, 0, piece.Length);
                buffer[offset + i] = piece[^left];
            }
            return count;
        }
    }

    [Fact]
    public void UnpluggedMicrophone_IsSilence_AndComesBack()
    {
        var d = new Devices(10, 0);
        d.Run(1);
        d.MicStalled = true;
        d.Run(120);
        Assert.DoesNotContain(d.Played.TakeLast(OutputRate * 60), v => v != 0f);
        Assert.Equal(1, d.Provider.Underruns);
        d.MicStalled = false;
        d.Run(1);
        Assert.True(LargestJump(d.Played, d.Played.Count - OutputRate / 2, d.Played.Count) < 1e-3);
        Assert.Equal(10, d.Provider.TargetMs, 1);
    }

    [Fact]
    public void OddReadSizes_AreFilledCompletely()
    {
        var buffer = new BufferedWaveProvider(new WaveFormat(44100, 16, 2)) { DiscardOnBufferOverflow = true };
        var p = new BufferedResamplingSampleProvider(buffer, OutputRate, 10);
        Assert.Equal(OutputRate, p.WaveFormat.SampleRate);
        Assert.Equal(2, p.WaveFormat.Channels);
        var chunk = new byte[441 * 4];
        var y = new float[9000];
        foreach (int size in new[] { 960, 2, 6000, 958, 34, 9000, 480 })
        {
            for (int i = 0; i < 5; i++) buffer.AddSamples(chunk, 0, chunk.Length);
            Array.Fill(y, float.NaN);
            Assert.Equal(size, p.Read(y, 0, size));
            Assert.DoesNotContain(y[..size], v => v != 0f);
        }
    }

    // ---- a clock too far off to be steered (from the drift compensation of 1.13.0) ----

    [Fact]
    public void Drift_KeepsBacklogBounded_WhenMicRunsFast()
    {
        var fmt = new WaveFormat(48000, 16, 2);
        var buffer = new BufferedWaveProvider(fmt) { BufferDuration = TimeSpan.FromSeconds(2), DiscardOnBufferOverflow = true };
        var drift = new BufferedResamplingSampleProvider(buffer, 48000, targetMs: 40);
        var rng = new Random(1);
        var chunk = new byte[512 * 4];
        var outBuf = new float[960];
        double pending = 0, maxMs = 0;
        for (int i = 0; i < 60000; i++) // 600 s at 10 ms steps, producer 0.3% fast
        {
            pending += 480 * 1.003;
            int push = (int)pending; pending -= push;
            rng.NextBytes(chunk.AsSpan(0, push * 4));
            buffer.AddSamples(chunk, 0, push * 4);
            drift.Read(outBuf, 0, outBuf.Length);
            if (i > 100) maxMs = Math.Max(maxMs, buffer.BufferedBytes / (double)fmt.AverageBytesPerSecond * 1000);
        }
        Assert.True(drift.Corrections > 0);
        Assert.True(maxMs <= 80, $"backlog reached {maxMs:F0} ms");
    }

    [Fact]
    public void Drift_CorrectionNeverInsertsSilence()
    {
        var fmt = new WaveFormat(48000, 16, 2);
        var buffer = new BufferedWaveProvider(fmt) { BufferDuration = TimeSpan.FromSeconds(2), DiscardOnBufferOverflow = true };
        var drift = new BufferedResamplingSampleProvider(buffer, 48000, targetMs: 40);
        var chunk = new byte[512 * 4];
        for (int i = 0; i < chunk.Length; i += 2) { chunk[i] = 0xE8; chunk[i + 1] = 0x03; } // constant non-zero
        var outBuf = new float[960];
        double pending = 0;
        int zeros = 0;
        for (int i = 0; i < 20000; i++)
        {
            pending += 480 * 1.003;
            int push = (int)pending; pending -= push;
            buffer.AddSamples(chunk, 0, push * 4);
            int read = drift.Read(outBuf, 0, outBuf.Length);
            if (i > 50) zeros += outBuf.Take(read).Count(v => v == 0f);
        }
        Assert.True(drift.Corrections > 0);
        Assert.Equal(0, zeros);
    }
}
