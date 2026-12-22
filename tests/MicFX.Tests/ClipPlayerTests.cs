using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

public sealed class ClipPlayerTests : IDisposable
{
    private const int Rate = ClipPlayer.SampleRate;
    private const int Block = 960; // 10 ms stereo

    private readonly ClipPlayer player = new();
    private readonly List<object> ended = new();

    public ClipPlayerTests() => player.ClipEnded += clip => { lock (ended) ended.Add(clip); };

    public void Dispose() => player.Dispose();

    /// <summary>A clip in memory: sample = f(frame), identical in all channels, with hooks for a misbehaving decoder.</summary>
    private sealed class FakeSource : IClipSource
    {
        private readonly Func<long, float> f;
        private long position;

        public FakeSource(long frames, Func<long, float> f, int rate = Rate, int channels = 2)
        {
            Length = frames;
            this.f = f;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        }

        public WaveFormat WaveFormat { get; }
        public long Length { get; init; }
        public long TrueLength { get; init; } = -1;
        public Action<long>? BeforeRead { get; set; }
        public int Disposals;
        public int DisposedOnThread;
        public long Position { get => position; set => position = value; }

        public int Read(float[] buffer, int offset, int count)
        {
            BeforeRead?.Invoke(position);
            Assert.Equal(0, Disposals);
            int channels = WaveFormat.Channels;
            long end = TrueLength >= 0 ? TrueLength : Length;
            // Short reads, as decoders return them.
            int frames = (int)Math.Min(Math.Min(count / channels, 500), end - position);
            for (int i = 0; i < frames; i++, position++)
                for (int ch = 0; ch < channels; ch++)
                    buffer[offset + i * channels + ch] = f(position);
            return frames * channels;
        }

        public void Dispose()
        {
            Disposals++;
            DisposedOnThread = Environment.CurrentManagedThreadId;
        }
    }

    private static void WaitFor(Func<bool> condition, string what) =>
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "Timed out waiting for " + what);

    /// <summary>Waits until the clip has joined the mix with its ring full (or completely decoded).</summary>
    private static void WaitUntilDecoded(object handle)
    {
        var clip = (ClipStream)handle;
        WaitFor(() => clip.Joined && !clip.HasRoom, "the feeder");
    }

    /// <summary>Reads like the audio thread, but never faster than the feeder, so nothing is late.</summary>
    private float[] Play(object handle, int frames)
    {
        var clip = (ClipStream)handle;
        var output = new float[frames * 2];
        for (int at = 0; at < output.Length; at += Block)
        {
            int count = Math.Min(Block, output.Length - at);
            WaitFor(() => clip.IsReady || clip.IsOver, "the feeder");
            player.Read(output, at, count);
        }
        return output;
    }

    private int EndedCount { get { lock (ended) return ended.Count; } }

    // ---------- content ----------

    [Fact]
    public void NothingPlaying_IsSilence_OverWhateverWasInTheBuffer()
    {
        var buffer = Enumerable.Repeat(1f, Block).ToArray();
        Assert.Equal(Block, player.Read(buffer, 0, Block));
        Assert.All(buffer, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Clip_PlaysCompletely_ThenEndsOnce_WithItsFileClosedOffTheAudioThread()
    {
        const int frames = 100_000; // two rings' worth
        var source = new FakeSource(frames, i => i + 1);
        var handle = player.Play(source, 0.5f, loop: false);
        WaitUntilDecoded(handle);

        var output = Play(handle, frames + 1000);
        for (int i = 0; i < frames; i++)
        {
            Assert.Equal((i + 1) * 0.5f, output[2 * i]);
            Assert.Equal((i + 1) * 0.5f, output[2 * i + 1]);
        }
        Assert.All(output[(2 * frames)..], s => Assert.Equal(0f, s));

        WaitFor(() => EndedCount > 0, "ClipEnded");
        player.Stop(handle); // too late, and not a second end
        player.StopAll();
        Assert.Same(handle, Assert.Single(ended));
        Assert.Null(player.Progress(handle));
        Assert.Equal(1, source.Disposals);
        Assert.NotEqual(Environment.CurrentManagedThreadId, source.DisposedOnThread);
    }

    [Fact]
    public void Loop_IsGapless_FromTheStartPosition()
    {
        const int frames = 7001, start = 1234;
        var source = new FakeSource(frames, i => i) { Position = start };
        var handle = player.Play(source, 1f, loop: true);
        WaitUntilDecoded(handle);

        var output = Play(handle, 60_000);
        for (int i = 0; i < 60_000; i++)
            Assert.Equal(start + i % (frames - start), (int)output[2 * i]);
        Assert.Equal(0, EndedCount);
    }

    [Fact]
    public void Loop_IsGapless_WhenResampled()
    {
        // 100 periods of 441 Hz at 44.1 kHz: a loop of it is an endless sine.
        const int frames = 10_000;
        var source = new FakeSource(frames, i => MathF.Sin(2 * MathF.PI * i / 100f), rate: 44100);
        var handle = player.Play(source, 1f, loop: true);
        WaitUntilDecoded(handle);

        var output = Play(handle, 5 * Rate / 4);
        double step = 2 * Math.PI * 441 / Rate;
        // A sine obeys x[n+1] + x[n-1] = 2 cos(w) x[n]; a gap or a repeated sample breaks it.
        double worst = 0;
        for (int i = 1000; i < output.Length / 2 - 1; i++)
            worst = Math.Max(worst, Math.Abs(output[2 * (i + 1)] + output[2 * (i - 1)] - 2 * Math.Cos(step) * output[2 * i]));
        Assert.True(worst < 2e-3, $"Discontinuity of {worst:0.0000} at a loop seam");
    }

    [Fact]
    public void MonoClip_PlaysOnBothChannels_Resampled()
    {
        const int frames = 44100;
        var source = new FakeSource(frames, _ => 0.5f, rate: 44100, channels: 1);
        var handle = player.Play(source, 1f, loop: false);
        WaitUntilDecoded(handle);
        var output = Play(handle, 60_000);
        int length = Array.FindLastIndex(output, s => s != 0) / 2;
        Assert.InRange(length, Rate - 100, Rate + 100); // one second stays one second
        for (int i = 200; i < length - 200; i++)
        {
            Assert.Equal(0.5f, output[2 * i], 0.01f);
            Assert.Equal(output[2 * i], output[2 * i + 1]);
        }
    }

    [Fact]
    public void Clips_AreAddedUp()
    {
        var a = player.Play(new FakeSource(20_000, _ => 0.25f), 1f, loop: false);
        var b = player.Play(new FakeSource(20_000, _ => 0.5f), 1f, loop: true);
        WaitUntilDecoded(a);
        WaitUntilDecoded(b);
        var buffer = new float[Block];
        player.Read(buffer, 0, Block);
        Assert.All(buffer, s => Assert.Equal(0.75f, s));
        player.Stop(a);
        player.Read(buffer, 0, Block);
        Assert.All(buffer, s => Assert.Equal(0.5f, s));
    }

    // ---------- timing ----------

    [Fact]
    public void Clip_StartsWithItsFirstSample_SoonAfterPlay()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        player.Play(new FakeSource(Rate, i => i + 1), 1f, loop: false);
        var buffer = new float[Block];
        while (buffer[0] == 0 && clock.ElapsedMilliseconds < 5000)
            player.Read(buffer, 0, Block);
        Assert.Equal(1f, buffer[0]); // from the beginning, at the start of a block
        Assert.True(clock.ElapsedMilliseconds < 500, $"Took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void StuckReader_NeverBlocksRead_AndSilenceIsPlayed()
    {
        using var stuck = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var source = new FakeSource(Rate * 5, _ => 0.5f)
        {
            BeforeRead = position =>
            {
                if (position < Rate / 2) return;
                stuck.Set();
                release.Wait(TimeSpan.FromSeconds(20));
            }
        };
        var handle = player.Play(source, 1f, loop: false);
        Assert.True(stuck.Wait(TimeSpan.FromSeconds(10)));

        // The disk hangs. One second of audio still comes out at once: what
        // was decoded, then silence.
        var output = new float[Rate * 2];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int at = 0; at < output.Length; at += Block) player.Read(output, at, Block);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"Read took {clock.ElapsedMilliseconds} ms");
        int played = Array.IndexOf(output, 0f);
        Assert.InRange(played / 2, Rate / 2 - 2 * ClipStream.ChunkFrames, Rate / 2 + ClipStream.ChunkFrames);
        Assert.All(output[played..], s => Assert.Equal(0f, s));
        Assert.Equal(0, EndedCount); // late is not over
        double held = player.Progress(handle)!.Value;
        Assert.Equal(played / 2 / (Rate * 5.0), held, 0.001);

        // It recovers: the clip goes on where it was.
        release.Set();
        var clip = (ClipStream)handle;
        WaitFor(() => clip.Buffered > Block, "the feeder");
        player.Read(output, 0, Block);
        Assert.Equal(0.5f, output[0]);
    }

    [Fact]
    public void StopDuringDecode_ReturnsAtOnce_AndTheFeederClosesTheFile()
    {
        using var decoding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var source = new FakeSource(Rate, _ => 0.5f)
        {
            BeforeRead = _ => { decoding.Set(); release.Wait(TimeSpan.FromSeconds(20)); }
        };
        var handle = player.Play(source, 1f, loop: true);
        Assert.True(decoding.Wait(TimeSpan.FromSeconds(10)));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        player.Stop(handle);
        Assert.True(clock.ElapsedMilliseconds < 1000);
        Assert.Same(handle, Assert.Single(ended));
        Assert.Equal(0, source.Disposals); // still being read

        release.Set();
        player.Stop(handle, waitForFile: TimeSpan.FromSeconds(10));
        Assert.Equal(1, source.Disposals);
        Assert.NotEqual(Environment.CurrentManagedThreadId, source.DisposedOnThread);
        var buffer = new float[Block];
        player.Read(buffer, 0, Block);
        Assert.All(buffer, s => Assert.Equal(0f, s)); // it never joins the mix
        Assert.Single(ended);
    }

    [Fact]
    public void StopAll_EndsEveryClipOnce_AndNewClipsStillPlay()
    {
        var handles = Enumerable.Range(0, 5)
            .Select(_ => player.Play(new FakeSource(Rate * 3, _ => 0.1f), 1f, loop: true)).ToList();
        player.StopAll();
        player.StopAll();
        Assert.Equal(handles.ToHashSet(), ended.ToHashSet());
        Assert.Equal(5, ended.Count);

        var next = player.Play(new FakeSource(Rate, _ => 0.25f), 1f, loop: false);
        WaitUntilDecoded(next);
        var buffer = new float[Block];
        player.Read(buffer, 0, Block);
        Assert.All(buffer, s => Assert.Equal(0.25f, s));
    }

    [Fact]
    public void FailingDecoder_EndsTheClip_NotTheAudio()
    {
        var source = new FakeSource(Rate, _ => 0.5f)
        {
            BeforeRead = position => { if (position > 10_000) throw new IOException("The disk is gone"); }
        };
        var handle = player.Play(source, 1f, loop: true);
        WaitUntilDecoded(handle);
        var output = Play(handle, 20_000);
        Assert.Equal(0.5f, output[0]);
        Assert.Equal(0f, output[^1]);
        WaitFor(() => EndedCount == 1, "ClipEnded");
        Assert.Equal(1, source.Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyClip_EndsInsteadOfSpinning(bool loop)
    {
        var handle = player.Play(new FakeSource(0, _ => 1f), 1f, loop);
        WaitUntilDecoded(handle);
        Play(handle, 480);
        WaitFor(() => EndedCount == 1, "ClipEnded");
    }

    // ---------- progress ----------

    [Fact]
    public void Progress_FollowsWhatIsPlayed_NotWhatIsDecoded()
    {
        var handle = player.Play(new FakeSource(Rate * 2, _ => 0.1f), 1f, loop: false);
        WaitUntilDecoded(handle); // the decoder is at half of the clip now
        Assert.Equal(0, player.Progress(handle)!.Value, 0.001);
        Play(handle, Rate / 2);
        Assert.Equal(0.25, player.Progress(handle)!.Value, 0.001);
        Play(handle, Rate);
        Assert.Equal(0.75, player.Progress(handle)!.Value, 0.001);
    }

    [Fact]
    public void Progress_WrapsWithTheLoop_AndLearnsItsTrueLength()
    {
        // The file claims 2 s and holds 1.5 s, as MP3 files do in small.
        var source = new FakeSource(44100 * 2, _ => 0.1f, rate: 44100) { TrueLength = 44100 * 3 / 2 };
        var handle = player.Play(source, 1f, loop: true);
        WaitUntilDecoded(handle);
        Play(handle, Rate); // the feeder has seen the end of the first pass
        WaitUntilDecoded(handle);
        Assert.Equal(1.0 / 1.5, player.Progress(handle)!.Value, 0.002);
        Play(handle, Rate);
        Assert.Equal(0.5 / 1.5, player.Progress(handle)!.Value, 0.002);
    }

    // ---------- audio thread ----------

    [Fact]
    public void Read_AllocatesNothing()
    {
        var handle = player.Play(new FakeSource(Rate, _ => 0.1f), 1f, loop: true);
        WaitUntilDecoded(handle);
        var buffer = new float[Block];
        player.Read(buffer, 0, Block);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) player.Read(buffer, 0, Block);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void Dispose_StopsTheFeeder_AndClosesTheFiles()
    {
        var source = new FakeSource(Rate, _ => 0.1f);
        player.Play(source, 1f, loop: true);
        player.Dispose();
        Assert.Equal(1, source.Disposals);
        Assert.Single(ended);
        Assert.Throws<ObjectDisposedException>(() => player.Play(new FakeSource(1, _ => 0), 1f, false));
    }

    // ---------- files ----------

    [Fact]
    public void WavFile_SkipsItsLeadIn_AndIsFreeToDeleteAfterStop()
    {
        string path = Path.Combine(Path.GetTempPath(), $"micfx-clip-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(Rate, 16, 1)))
            for (int i = 0; i < Rate; i++) writer.WriteSample(i < Rate / 4 ? 0f : 0.5f);
        try
        {
            var source = new FileClipSource(path, startSeconds: 0.25);
            Assert.Equal(Rate / 4, source.Position);
            Assert.Equal(Rate, source.Length);
            var handle = player.Play(source, 1f, loop: true);
            WaitUntilDecoded(handle);
            var output = Play(handle, 2 * Rate);
            Assert.All(output, s => Assert.Equal(0.5f, s, 0.001f)); // never the lead-in, not even after a loop
            player.Stop(handle, waitForFile: TimeSpan.FromSeconds(10));
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
