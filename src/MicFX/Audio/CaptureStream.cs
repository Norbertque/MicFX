using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// A WASAPI microphone stream with a thread of its own; how it is opened and
/// read is up to the derived classes.
///
/// It exists because NAudio's WasapiCapture (2.2.1) can end the whole app: it
/// stops the stream outside of any error handling, on a background thread. That
/// call can fail when the device is lost: it has for NAudio users who unplugged
/// a USB mic, and Microsoft documents it for a stopped Windows audio service.
/// Here everything that goes wrong once the stream is open arrives in
/// RecordingStopped, whatever it was.
/// </summary>
public abstract class CaptureStream : IWaveIn
{
    protected const long TicksPerMs = 10_000; // WASAPI counts in 100 ns

    private readonly SynchronizationContext? context = SynchronizationContext.Current;
    private byte[] packet = Array.Empty<byte>();
    private WaveInEventArgs? packetArgs;
    private Thread? thread;
    private volatile bool stopping;
    private bool disposed;

    /// <summary>What the stream delivers; for a shared stream known once it is started.</summary>
    public WaveFormat WaveFormat { get; set; } = new(48000, 16, 1);

    /// <summary>Raised on the capture thread. The buffer is used again for the next packet.</summary>
    public event EventHandler<WaveInEventArgs>? DataAvailable;

    /// <summary>
    /// Raised once when the stream has ended, with the exception if it failed.
    /// Like NAudio's classes, on the SynchronizationContext it was created on.
    /// </summary>
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    /// <summary>Wakes the capture thread: set by Windows when there is data, and by StopRecording.</summary>
    protected AutoResetEvent Wake { get; } = new(false);

    protected bool Stopping => stopping;

    /// <summary>Opens the stream, on the caller's thread. What it throws goes to the caller.</summary>
    protected abstract void Open();

    /// <summary>Starts the stream and delivers its data until <see cref="Stopping"/>, on the capture thread.</summary>
    protected abstract void Capture();

    /// <summary>Stops the stream, on the capture thread. Called even when Capture has failed.</summary>
    protected abstract void Halt();

    /// <summary>Lets go of the device. The capture thread has ended by then, or never started.</summary>
    protected abstract void Release();

    public void StartRecording()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (thread != null) throw new InvalidOperationException("Already started.");
        try
        {
            Open();
            var started = new Thread(Run) { IsBackground = true, Name = "MicFX capture" };
            thread = started; // before it runs: its events may ask for it
            started.Start();
        }
        catch
        {
            thread = null;
            Release();
            throw;
        }
    }

    private void Run()
    {
        Exception? failure = null;
        try
        {
            Capture();
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        try
        {
            Halt();
        }
        catch (Exception ex)
        {
            failure ??= ex; // the first one says more
        }

        var stopped = new StoppedEventArgs(failure);
        if (context == null) RecordingStopped?.Invoke(this, stopped);
        else context.Post(_ => RecordingStopped?.Invoke(this, stopped), null);
    }

    /// <summary>Copies a packet out of Windows' buffer, gives that back at once, and passes the packet on.</summary>
    protected void Deliver(AudioCaptureClient packets, IntPtr data, int frames, AudioClientBufferFlags flags)
    {
        int bytes = frames * WaveFormat.BlockAlign;
        var buffer = PacketBuffer(bytes);
        if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(buffer, 0, bytes);
        else Marshal.Copy(data, buffer, 0, bytes);
        packets.ReleaseBuffer(frames);
        PassOn(bytes);
    }

    /// <summary>The buffer for the next packet; pass it on with <see cref="PassOn"/>.</summary>
    protected byte[] PacketBuffer(int bytes)
    {
        if (packet.Length < bytes)
        {
            packet = new byte[bytes];
            packetArgs = null;
        }
        return packet;
    }

    protected void PassOn(int bytes)
    {
        // Packets are nearly always of the same size, so this allocates next to nothing.
        if (packetArgs?.BytesRecorded != bytes) packetArgs = new WaveInEventArgs(packet, bytes);
        DataAvailable?.Invoke(this, packetArgs);
    }

    public void StopRecording()
    {
        if (disposed) return;
        stopping = true;
        Wake.Set();
    }

    public void Dispose()
    {
        if (disposed) return;
        StopRecording();
        disposed = true;
        if (thread != Thread.CurrentThread) thread?.Join(); // a listener may close it from its own events
        Release();
        Wake.Dispose();
        GC.SuppressFinalize(this);
    }
}
