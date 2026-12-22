using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MicFX.Audio;

/// <summary>
/// A decoded audio file as the feeder thread reads it: float samples at the
/// file's own rate, mono or stereo, that can be rewound. Used by one thread
/// at a time, so it may be slow and needs no locking.
/// </summary>
public interface IClipSource : ISampleProvider, IDisposable
{
    /// <summary>Position of the next sample read, in frames from the start of the file.</summary>
    long Position { get; set; }

    /// <summary>Length in frames, as the file states it (an estimate for some formats).</summary>
    long Length { get; }
}

/// <summary>A clip read from disk through NAudio.</summary>
public sealed class FileClipSource : IClipSource
{
    private readonly AudioFileReader reader;

    /// <param name="startSeconds">Where to start (after a silent lead-in); ignored when past the end.</param>
    public FileClipSource(string path, double startSeconds = 0)
    {
        reader = new AudioFileReader(path);
        if (startSeconds > 0 && startSeconds < reader.TotalTime.TotalSeconds)
            reader.CurrentTime = TimeSpan.FromSeconds(startSeconds);
    }

    public WaveFormat WaveFormat => reader.WaveFormat;

    public long Position
    {
        get => reader.Position / reader.WaveFormat.BlockAlign;
        set => reader.Position = value * reader.WaveFormat.BlockAlign;
    }

    public long Length => reader.Length / reader.WaveFormat.BlockAlign;

    public int Read(float[] buffer, int offset, int count) => reader.Read(buffer, offset, count);

    public void Dispose() => reader.Dispose();
}

/// <summary>
/// Plays the soundboard clips: 48 kHz stereo out, any number of clips at once.
///
/// Reading a file, decoding and resampling can take as long as the disk and
/// the decoder please, so none of it happens on the audio thread, where a
/// delay would interrupt the voice as well. One feeder thread does it all and
/// keeps about a second of finished audio per clip in a ring; Read only adds
/// those samples up. It takes no lock, allocates nothing, and plays silence
/// for a clip whose samples are late.
///
/// A clip joins the mix once its first <see cref="PrefillFrames"/> are
/// decoded, which takes a few milliseconds and does not hold up the caller.
/// Its file is opened by the caller and closed by the feeder.
/// </summary>
public sealed class ClipPlayer : ISampleProvider, IDisposable
{
    public const int SampleRate = 48000;

    /// <summary>Decoded before a clip starts: more than one read of the output device (50 ms).</summary>
    internal const int PrefillFrames = SampleRate / 10;

    // How often the feeder tops up the rings while clips play: a small part of
    // the second they hold. It sleeps when nothing plays.
    private static readonly TimeSpan TopUpInterval = TimeSpan.FromMilliseconds(50);

    // Guards the lists and `mix` replacements. Never taken by the audio thread.
    private readonly object gate = new();
    private readonly List<ClipStream> playing = new();  // ClipEnded still to come
    private readonly List<ClipStream> incoming = new(); // not yet seen by the feeder
    private readonly AutoResetEvent wake = new(false);
    private Thread? feeder;
    private bool closing;

    // The clips the audio thread adds up. Replaced as a whole, never changed.
    private ClipStream[] mix = Array.Empty<ClipStream>();

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, ClipStream.Channels);

    /// <summary>
    /// Raised exactly once per clip, when it has been played to the end or was
    /// stopped. Comes from the feeder thread or from the thread that stopped it.
    /// </summary>
    public event Action<object>? ClipEnded;

    /// <summary>
    /// Starts a clip from the source's current position; loops return to that
    /// point. Takes over the source. Returns the handle for Stop and Progress.
    /// </summary>
    public object Play(IClipSource source, float volume, bool loop)
    {
        var clip = new ClipStream(source, volume, loop);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            playing.Add(clip);
            incoming.Add(clip);
            if (feeder == null)
            {
                feeder = new Thread(Feed)
                {
                    Name = "MicFX clip feeder",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal, // short bursts that must not wait long behind a busy game
                };
                feeder.Start();
            }
        }
        wake.Set();
        return clip;
    }

    /// <summary>
    /// Stops a clip; nothing happens if it has ended already. The file is
    /// closed by the feeder shortly after: a caller that is about to delete it
    /// can wait for that with <paramref name="waitForFile"/>.
    /// </summary>
    public void Stop(object handle, TimeSpan waitForFile = default)
    {
        if (handle is not ClipStream clip) return;
        bool ended;
        lock (gate)
        {
            clip.Stop();
            ended = playing.Remove(clip);
            RemoveFromMix(clip);
        }
        wake.Set();
        if (ended) ClipEnded?.Invoke(clip);
        if (waitForFile > TimeSpan.Zero) clip.SourceClosed.Wait(waitForFile);
    }

    public void StopAll()
    {
        ClipStream[] stopped;
        lock (gate)
        {
            stopped = playing.ToArray();
            foreach (var clip in stopped) clip.Stop();
            playing.Clear();
            Volatile.Write(ref mix, Array.Empty<ClipStream>());
        }
        wake.Set();
        foreach (var clip in stopped) ClipEnded?.Invoke(clip);
    }

    /// <summary>
    /// How much of a clip has been played, 0..1 from where it started (loops
    /// wrap around); null once it has ended. This follows the output, not the
    /// decoder, which is about a second ahead.
    /// </summary>
    public double? Progress(object handle)
    {
        if (handle is not ClipStream clip) return null;
        lock (gate)
            if (!playing.Contains(clip)) return null;
        return clip.Progress;
    }

    /// <summary>Audio thread: the sum of all clips. Always returns a full buffer.</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        foreach (var clip in Volatile.Read(ref mix))
            clip.AddTo(buffer, offset, count);
        return count;
    }

    // ---------- feeder thread ----------

    private void Feed()
    {
        var clips = new List<ClipStream>();
        var chunk = new float[ClipStream.ChunkFrames * ClipStream.Channels];
        while (true)
        {
            bool stop;
            lock (gate)
            {
                clips.AddRange(incoming);
                incoming.Clear();
                stop = closing;
            }

            for (int i = clips.Count - 1; i >= 0; i--)
            {
                if (!clips[i].IsOver) continue;
                Retire(clips[i]);
                clips.RemoveAt(i);
            }
            if (stop && clips.Count == 0) return;

            // One chunk at a time, always for the clip with the least in
            // reserve, so a new clip goes first and none waits for another's
            // whole ring.
            ClipStream? next = null;
            foreach (var clip in clips)
                if (clip.HasRoom && (next == null || clip.Buffered < next.Buffered)) next = clip;
            if (next == null)
            {
                if (clips.Count == 0) wake.WaitOne();
                else wake.WaitOne(TopUpInterval);
                continue;
            }
            next.Fill(chunk);
            if (!next.Joined && next.IsReady) Join(next);
        }
    }

    private void Join(ClipStream clip)
    {
        lock (gate)
        {
            if (playing.Contains(clip)) // not stopped meanwhile
                Volatile.Write(ref mix, mix.Append(clip).ToArray());
        }
        clip.Joined = true;
    }

    private void Retire(ClipStream clip)
    {
        clip.CloseSource();
        bool ended;
        lock (gate)
        {
            ended = playing.Remove(clip);
            RemoveFromMix(clip);
        }
        if (ended) ClipEnded?.Invoke(clip);
    }

    private void RemoveFromMix(ClipStream clip)
    {
        if (Array.IndexOf(mix, clip) >= 0)
            Volatile.Write(ref mix, mix.Where(c => c != clip).ToArray());
    }

    public void Dispose()
    {
        StopAll();
        Thread? running;
        lock (gate)
        {
            closing = true;
            running = feeder;
        }
        wake.Set();
        running?.Join(TimeSpan.FromSeconds(1)); // longer only if the disk hangs; it is a background thread
    }
}

/// <summary>
/// One playing clip: the decoding chain on the feeder's side, a ring of
/// finished 48 kHz stereo samples in the middle, and the audio thread at the
/// other end. The ring has one writer and one reader, so two counters are all
/// the coordination it needs: each side moves only its own, after touching the
/// samples.
/// </summary>
internal sealed class ClipStream
{
    public const int Channels = 2;

    /// <summary>Decoded in one go: 43 ms, so that one clip never keeps the feeder for long.</summary>
    public const int ChunkFrames = 2048;

    private readonly float[] ring = new float[ClipPlayer.SampleRate * Channels]; // 1 s
    private long written;   // samples, moved by the feeder
    private long played;    // samples, moved by the audio thread
    private bool complete;  // everything is written: the clip ends when the ring is empty
    private bool stopped;
    private bool finished;  // the audio thread has played the last sample

    private readonly IClipSource source;
    private readonly PassReader pass;
    private readonly ISampleProvider decoded;
    private readonly bool loop;
    private double passSamples; // length of the clip (one pass of a loop) in ring samples
    private bool sourceClosed;
    private bool joined;

    /// <summary>Set once the source is disposed, so its file can be deleted.</summary>
    public ManualResetEventSlim SourceClosed { get; } = new();

    /// <summary>Set by the feeder once the clip has been added to the mix.</summary>
    public bool Joined { get => Volatile.Read(ref joined); set => Volatile.Write(ref joined, value); }

    public ClipStream(IClipSource source, float volume, bool loop)
    {
        this.source = source;
        this.loop = loop;
        pass = new PassReader(source, loop);
        ISampleProvider chain = Resample(pass);
        if (chain.WaveFormat.Channels == 1)
            chain = new MonoToStereoSampleProvider(chain);
        decoded = new VolumeSampleProvider(chain) { Volume = volume };
        passSamples = ToRingSamples(source.Length - source.Position);
    }

    /// <summary>
    /// The one place where a clip is brought to the output's sample rate. It
    /// sits after the loop, so a loop is one endless stream to it and the seam
    /// needs no care here. Runs on the feeder thread: quality may cost time.
    /// </summary>
    private static ISampleProvider Resample(ISampleProvider clip) =>
        clip.WaveFormat.SampleRate == ClipPlayer.SampleRate
            ? clip
            : new SincResamplingSampleProvider(clip, ClipPlayer.SampleRate);

    private double ToRingSamples(long sourceFrames) =>
        (double)sourceFrames * ClipPlayer.SampleRate / source.WaveFormat.SampleRate * Channels;

    // ---------- any thread ----------

    public void Stop() => Volatile.Write(ref stopped, true);

    public double Progress
    {
        get
        {
            double length = Volatile.Read(ref passSamples);
            if (length <= 0) return 1;
            double position = Volatile.Read(ref played) / length;
            return loop ? position - Math.Floor(position) : Math.Min(position, 1);
        }
    }

    // ---------- feeder thread ----------

    /// <summary>Samples decoded but not yet played.</summary>
    public int Buffered => (int)(written - Volatile.Read(ref played));

    public bool HasRoom => !complete && ring.Length - Buffered >= ChunkFrames * Channels;

    /// <summary>Enough decoded to start playing.</summary>
    public bool IsReady => complete || Buffered >= ClipPlayer.PrefillFrames * Channels;

    /// <summary>Nothing left to do for this clip but to clean up.</summary>
    public bool IsOver => Volatile.Read(ref stopped) || Volatile.Read(ref finished);

    /// <summary>Decodes the next chunk into the ring. Call only when there is room.</summary>
    public void Fill(float[] chunk)
    {
        int count = 0;
        try
        {
            while (count < chunk.Length)
            {
                int n = decoded.Read(chunk, count, chunk.Length - count);
                if (n <= 0) break;
                count += n;
            }
        }
        catch
        {
            count = 0; // damaged or vanished file: the clip ends with what it has
        }

        int start = (int)(written % ring.Length);
        int first = Math.Min(count, ring.Length - start);
        Array.Copy(chunk, 0, ring, start, first);
        Array.Copy(chunk, first, ring, 0, count - first);
        Volatile.Write(ref written, written + count);

        if (count < chunk.Length)
        {
            Volatile.Write(ref passSamples, (double)written); // the true length, not the file's estimate
            Volatile.Write(ref complete, true); // after `written`: see AddTo
            CloseSource();
        }
        else if (pass.LoopFrames > 0)
        {
            Volatile.Write(ref passSamples, ToRingSamples(pass.LoopFrames));
        }
    }

    public void CloseSource()
    {
        if (sourceClosed) return;
        sourceClosed = true;
        try { source.Dispose(); } catch { /* nothing more to do with it */ }
        SourceClosed.Set();
    }

    // ---------- audio thread ----------

    /// <summary>
    /// Adds the next samples to the mix, as far as they are decoded; what is
    /// missing stays silent, and playback continues from there next time.
    /// </summary>
    public void AddTo(float[] buffer, int offset, int count)
    {
        if (finished || Volatile.Read(ref stopped)) return;

        // In this order: if `complete` is seen, `written` is final.
        bool last = Volatile.Read(ref complete);
        long position = played;
        int available = (int)Math.Min(count, Volatile.Read(ref written) - position);

        int start = (int)(position % ring.Length);
        int first = Math.Min(available, ring.Length - start);
        for (int i = 0; i < first; i++)
            buffer[offset + i] += ring[start + i];
        for (int i = first; i < available; i++)
            buffer[offset + i] += ring[i - first];
        Volatile.Write(ref played, position + available);

        if (last && available < count) Volatile.Write(ref finished, true);
    }

    /// <summary>
    /// Reads the source from its starting position to the end, and over again
    /// for a loop, without a gap between the passes.
    /// </summary>
    private sealed class PassReader : ISampleProvider
    {
        private readonly IClipSource source;
        private readonly bool loop;
        private readonly long start;
        private long samplesInPass;

        public WaveFormat WaveFormat => source.WaveFormat;

        /// <summary>Measured length of a loop in source frames; 0 until the first pass is done.</summary>
        public long LoopFrames { get; private set; }

        public PassReader(IClipSource source, bool loop)
        {
            this.source = source;
            this.loop = loop;
            start = source.Position;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = source.Read(buffer, offset + total, count - total);
                if (n > 0)
                {
                    total += n;
                    samplesInPass += n;
                    continue;
                }
                if (!loop || samplesInPass == 0) break; // a loop of nothing would never return
                LoopFrames = samplesInPass / WaveFormat.Channels;
                samplesInPass = 0;
                source.Position = start;
            }
            return total;
        }
    }
}
