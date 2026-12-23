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
public sealed class ExclusiveCapture : CaptureStream
{
    /// <summary>Another app holds the device in exclusive mode.</summary>
    public const int DeviceInUse = unchecked((int)0x8889000A);
    /// <summary>Exclusive mode is switched off for the device in Windows.</summary>
    public const int NotAllowed = unchecked((int)0x8889000E);
    private const int BufferSizeNotAligned = unchecked((int)0x88890019);
    private const int BufferError = unchecked((int)0x88890018);

    private const int WaitMs = 200;

    private readonly MMDevice device;
    private readonly int bufferMs;
    private AudioClient? client;

    public ExclusiveCapture(MMDevice device, WaveFormat format, int bufferMs)
    {
        this.device = device;
        this.bufferMs = bufferMs;
        WaveFormat = format;
    }

    /// <summary>Throws when the device does not allow exclusive mode, is in use, or does not know the format.</summary>
    protected override void Open()
    {
        client = device.AudioClient; // a new one each time
        try
        {
            Initialize(client, bufferMs * TicksPerMs);
        }
        catch (COMException ex) when (ex.HResult == BufferSizeNotAligned)
        {
            // HD Audio takes only certain buffer sizes. The client knows
            // the nearest one now, but has to be created again to use it.
            long duration = (long)(1000.0 * TicksPerMs * client.BufferSize / WaveFormat.SampleRate + 0.5);
            client.Dispose();
            client = device.AudioClient;
            Initialize(client, duration);
        }
        client.SetEventHandle(Wake.SafeWaitHandle.DangerousGetHandle());
    }

    // With events in exclusive mode, buffer and period must be the same length.
    private void Initialize(AudioClient target, long duration) =>
        target.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.EventCallback,
            duration, duration, WaveFormat, Guid.Empty);

    protected override void Capture()
    {
        var packets = client!.AudioCaptureClient;
        client.Start();
        while (!Stopping)
        {
            if (!Wake.WaitOne(WaitMs))
            {
                // A device that is gone sends no more events: any call says so by throwing.
                _ = client.CurrentPadding;
                continue;
            }
            if (Stopping) break;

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
            if (frames > 0) Deliver(packets, data, frames, flags);
        }
    }

    protected override void Halt() => client?.Stop(); // null when closed from one of its own events

    protected override void Release()
    {
        client?.Dispose();
        client = null;
    }
}
