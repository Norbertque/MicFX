using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Watches a capture device for actual audio, without routing it anywhere.
///
/// Presence is not a usable signal for virtual microphones: Virtual Desktop's
/// mic (and similar) stays "Ready" in Windows whether or not the headset is
/// connected. What does change is the content — an idle virtual device emits
/// digital silence (WASAPI even flags the buffer as silent), while any live
/// microphone carries at least a noise floor. So the probe simply reports when
/// it last saw a non-zero sample.
/// </summary>
public sealed class MicActivityProbe : IDisposable
{
    // Windows collects this much before it is lost; NAudio looks every half of
    // it. Four looks a second are plenty: the caller asks once a second whether
    // there was sound in the last 1.5 s, so a look 0.25 s late still counts at
    // the next question, while each look wakes a CPU core.
    private const int BufferMs = 500;

    private WasapiCapture? capture;
    private SoundMark lastSound = new();

    /// <summary>When one stream last carried sound; a late callback of an old stream cannot touch the next one's.</summary>
    private sealed class SoundMark
    {
        public DateTime Utc = DateTime.MinValue;
    }

    // A device that could not be opened is retried after a pause, not on
    // every call (the caller polls once a second).
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(10);
    private string? failedDeviceId;
    private DateTime failedAtUtc;

    /// <summary>Device currently being watched, or null.</summary>
    public string? DeviceId { get; private set; }

    /// <summary>Set when the device could not be opened (busy, exclusive-mode holder, …).</summary>
    public bool Failed { get; private set; }

    public bool HasSoundWithin(TimeSpan window) => DateTime.UtcNow - lastSound.Utc <= window;

    /// <summary>Already listening to this device, so there is nothing to open.</summary>
    public bool IsWatching(string deviceId) => capture != null && DeviceId == deviceId;

    /// <summary>Opening this device failed moments ago; try again later.</summary>
    public bool RecentlyFailed(string deviceId) =>
        failedDeviceId == deviceId && DateTime.UtcNow - failedAtUtc < RetryAfterFailure;

    public void Watch(MMDevice device)
    {
        string id = device.ID;
        if (IsWatching(id)) return;
        Stop();
        try
        {
            var opened = new WasapiCapture(device, false, BufferMs);
            capture = opened;
            var mark = lastSound = new SoundMark();
            opened.DataAvailable += (_, e) =>
            {
                if (!IsDigitalSilence(e.Buffer, e.BytesRecorded)) mark.Utc = DateTime.UtcNow;
            };
            // The stream can die while the device stays listed (a format
            // change, exclusive access by another app): open it again later
            // instead of listening to nothing. Raised on the caller's (UI) thread.
            opened.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null && ReferenceEquals(opened, capture)) Fail(id);
            };
            opened.StartRecording();
            DeviceId = id;
            Failed = false;
            failedDeviceId = null;
        }
        catch
        {
            Fail(id);
        }
    }

    private void Fail(string deviceId)
    {
        Stop();
        Failed = true;
        failedDeviceId = deviceId;
        failedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// True when every byte is zero. Works for any PCM/float format, since
    /// digital silence is all-zero bytes in each of them.
    /// </summary>
    public static bool IsDigitalSilence(byte[] buffer, int count)
    {
        for (int i = 0; i < count; i++)
            if (buffer[i] != 0) return false;
        return true;
    }

    /// <param name="wait">Return only once the device is free, which can take a quarter of a second.</param>
    public void Stop(bool wait = false)
    {
        var old = capture;
        capture = null;
        DeviceId = null;
        lastSound = new SoundMark();
        if (old == null) return;
        old.StopRecording();
        // Dispose waits for the stream's thread, which may be asleep until its
        // next look: too long to hold up the UI without need.
        var closed = Task.Run(() =>
        {
            try { old.Dispose(); } catch { /* the device may already be gone */ }
        });
        if (wait) closed.Wait(TimeSpan.FromSeconds(1));
    }

    public void Dispose() => Stop();
}
