using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Captures a microphone in WASAPI shared mode, in the format of the Windows
/// mixer. Opens the device exactly as NAudio's WasapiCapture does; for why it
/// is not that class, see <see cref="CaptureStream"/>.
/// </summary>
public sealed class SharedCapture : CaptureStream
{
    private readonly MMDevice device;
    private readonly int bufferMs;
    private readonly bool polled;
    private AudioClient? client;
    private int waitMs;

    /// <param name="bufferMs">How much Windows collects before data is lost.</param>
    /// <param name="polled">
    /// Look twice per buffer instead of being woken for every packet of 10 ms:
    /// for a stream that is only watched, so it hardly ever wakes the CPU.
    /// </param>
    public SharedCapture(MMDevice device, int bufferMs, bool polled = false)
    {
        this.device = device;
        this.bufferMs = bufferMs;
        this.polled = polled;
    }

    protected override void Open()
    {
        client = device.AudioClient; // a new one each time
        var format = client.MixFormat;
        var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
        if (!polled) flags |= AudioClientStreamFlags.EventCallback;
        client.Initialize(AudioClientShareMode.Shared, flags, bufferMs * TicksPerMs, 0, format, Guid.Empty);
        if (!polled) client.SetEventHandle(Wake.SafeWaitHandle.DangerousGetHandle());
        WaveFormat = format.AsStandardWaveFormat();

        int collectedMs = (int)(1000L * client.BufferSize / format.SampleRate); // Windows may take more than asked for
        waitMs = Math.Max(1, polled ? collectedMs / 2 : 3 * collectedMs);
    }

    protected override void Capture()
    {
        var packets = client!.AudioCaptureClient;
        client.Start();
        while (!Stopping)
        {
            // Without an event it looks all the same: if the device is gone, that throws.
            Wake.WaitOne(waitMs);
            while (!Stopping && packets.GetNextPacketSize() != 0)
            {
                var data = packets.GetBuffer(out int frames, out var flags);
                Deliver(packets, data, frames, flags);
            }
        }
    }

    protected override void Halt() => client?.Stop(); // null when closed from one of its own events

    protected override void Release()
    {
        client?.Dispose();
        client = null;
    }
}
