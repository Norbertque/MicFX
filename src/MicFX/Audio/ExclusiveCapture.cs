using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Captures a microphone in WASAPI exclusive mode, past the Windows mixer.
///
/// NAudio's WasapiCapture cannot do this (2.2.1). It passes the format
/// conversion flags, which exist only in shared mode, so opening always fails.
/// A subclass could leave those out, but not change the loop behind them: it
/// asks GetNextPacketSize until that says 0, and Microsoft documents the call as
/// not working for exclusive streams. Were it to keep saying "more", the loop
/// would never end and never let go of the mic. So this follows Microsoft's
/// pattern for exclusive streams: one buffer for each event.
/// </summary>
public sealed class ExclusiveCapture : IWaveIn
{
    /// <summary>Another app holds the device in exclusive mode.</summary>
    public const int DeviceInUse = unchecked((int)0x8889000A);
    /// <summary>Exclusive mode is switched off for the device in Windows.</summary>
    public const int NotAllowed = unchecked((int)0x8889000E);
    private const int BufferSizeNotAligned = unchecked((int)0x88890019);
    private const int BufferError = unchecked((int)0x88890018);

    private const long TicksPerMs = 10_000; // WASAPI counts in 100 ns
    private const int WaitMs = 200;

    private readonly MMDevice device;
    private readonly int bufferMs;
    private readonly SynchronizationContext? context = SynchronizationContext.Current;
    private readonly AutoResetEvent ready = new(false);
    private AudioClient? client;
    private Thread? thread;
    private volatile bool stopping;
    private bool disposed;

    public WaveFormat WaveFormat { get; set; }

    /// <summary>Raised on the capture thread.</summary>
    public event EventHandler<WaveInEventArgs>? DataAvailable;

    /// <summary>
    /// Raised when the stream has ended, with the exception if it failed. Like
    /// NAudio's classes, on the SynchronizationContext it was created on.
    /// </summary>
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public ExclusiveCapture(MMDevice device, WaveFormat format, int bufferMs)
    {
        this.device = device;
        this.bufferMs = bufferMs;
        WaveFormat = format;
    }

    /// <summary>Throws when the device does not allow exclusive mode, is in use, or does not know the format.</summary>
    public void StartRecording()
    {
        if (client != null) throw new InvalidOperationException("Already started.");
        client = Open();
        thread = new Thread(Run) { IsBackground = true, Name = "MicFX exclusive capture" };
        thread.Start();
    }

    private AudioClient Open()
    {
        var opened = device.AudioClient; // a new one each time
        try
        {
            try
            {
                Initialize(opened, bufferMs * TicksPerMs);
            }
            catch (COMException ex) when (ex.HResult == BufferSizeNotAligned)
            {
                // HD Audio takes only certain buffer sizes. The client knows
                // the nearest one now, but has to be created again to use it.
                long duration = (long)(1000.0 * TicksPerMs * opened.BufferSize / WaveFormat.SampleRate + 0.5);
                opened.Dispose();
                opened = device.AudioClient;
                Initialize(opened, duration);
            }
            opened.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    // With events in exclusive mode, buffer and period must be the same length.
    private void Initialize(AudioClient target, long duration) =>
        target.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback,
            duration, duration, WaveFormat, Guid.Empty);

    private void Run()
    {
        Exception? failure = null;
        var stream = client!;
        try
        {
            var packets = stream.AudioCaptureClient;
            int frameBytes = WaveFormat.BlockAlign;
            var buffer = new byte[stream.BufferSize * frameBytes];
            stream.Start();
            while (!stopping)
            {
                if (!ready.WaitOne(WaitMs))
                {
                    // A device that is gone sends no more events: any call says so by throwing.
                    _ = stream.CurrentPadding;
                    continue;
                }
                if (stopping) break;

                IntPtr data;
                int frames;
                AudioClientBufferFlags flags;
                try
                {
                    data = packets.GetBuffer(out frames, out flags);
                }
                catch (COMException ex) when (ex.HResult == BufferError)
                {
                    continue; // exclusive mode's way of saying that nothing is there yet
                }
                if (frames == 0) continue;
                int bytes = frames * frameBytes;
                if (buffer.Length < bytes) buffer = new byte[bytes];
                if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(buffer, 0, bytes);
                else Marshal.Copy(data, buffer, 0, bytes);
                packets.ReleaseBuffer(frames);
                DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytes));
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        try { stream.Stop(); } catch { /* the device may be gone */ }

        var stopped = new StoppedEventArgs(failure);
        if (context == null) RecordingStopped?.Invoke(this, stopped);
        else context.Post(_ => RecordingStopped?.Invoke(this, stopped), null);
    }

    public void StopRecording()
    {
        stopping = true;
        ready.Set();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopRecording();
        thread?.Join();
        thread = null;
        client?.Dispose();
        client = null;
        ready.Dispose();
    }
}
