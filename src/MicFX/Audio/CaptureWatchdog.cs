namespace MicFX.Audio;

/// <summary>What a capture stream has delivered so far.</summary>
/// <param name="Running">Time since the stream was opened.</param>
/// <param name="SinceData">Time since the last data, or since it was opened when there has been none.</param>
/// <param name="Rate">Data per second relative to what the format promises (1 = exactly); NaN while too early to tell.</param>
public readonly record struct CaptureFlow(TimeSpan Running, TimeSpan SinceData, long Bytes, double Rate, bool Exclusive);

/// <summary>
/// Counts what one capture stream delivers. Written by the capture thread, read
/// by the UI thread; a reading that mixes two moments is off by one packet,
/// which does not matter here.
/// </summary>
public sealed class CaptureMeter
{
    private readonly Func<long> clock;
    private readonly int bytesPerSecond;
    private readonly bool exclusive;
    private readonly long openedAt;
    private long bytes, firstBytes, firstAt, lastAt;

    /// <param name="clock">Milliseconds, for tests; the default is the system's uptime.</param>
    public CaptureMeter(int bytesPerSecond, bool exclusive, Func<long>? clock = null)
    {
        this.bytesPerSecond = bytesPerSecond;
        this.exclusive = exclusive;
        this.clock = clock ?? (() => Environment.TickCount64);
        openedAt = this.clock();
    }

    /// <summary>Capture thread. NAudio also reports looks that found nothing, with 0 bytes: those are not data.</summary>
    public void Add(int count)
    {
        if (count <= 0) return;
        long now = clock();
        if (bytes == 0)
        {
            firstBytes = count;
            firstAt = now;
        }
        Volatile.Write(ref lastAt, now);
        Volatile.Write(ref bytes, bytes + count);
    }

    public CaptureFlow Read()
    {
        long now = clock();
        long total = Volatile.Read(ref bytes);
        long last = total > 0 ? Volatile.Read(ref lastAt) : openedAt;
        // Timed from the first packet to the last: what it took to start does not count.
        double seconds = total > 0 ? (last - firstAt) / 1000.0 : 0;
        double rate = seconds >= 0.5 ? (total - firstBytes) / (seconds * bytesPerSecond) : double.NaN;
        return new CaptureFlow(
            TimeSpan.FromMilliseconds(now - openedAt), TimeSpan.FromMilliseconds(now - last), total, rate, exclusive);
    }
}

public enum CaptureVerdict
{
    Fine,
    /// <summary>The stream has gone quiet: open it again.</summary>
    Restart,
    /// <summary>Exclusive mode opened but does not deliver properly: open it in shared mode.</summary>
    RestartShared,
    /// <summary>Opening it again has not helped: leave it, and say so. Reported once.</summary>
    GiveUp
}

/// <summary>
/// Decides when a capture stream that is open but delivers nothing has to be
/// opened again. It looks at the amount of data, not at sound: a muted mic
/// delivers zeros at the usual rate, and so does Windows' own mixer for a
/// device with nothing to say. No data at all normally means a stream that died
/// without an error, but not always: a Bluetooth headset can take seconds to
/// open its microphone, and a virtual mic may stop whenever its app does. So a
/// new stream gets more time than a running one, every restart that does not
/// help is followed by a longer wait, and after a few it stops trying: the
/// stream stays open and is heard as soon as it delivers again.
/// </summary>
public sealed class CaptureWatchdog
{
    private static readonly TimeSpan RunningLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(3);

    // Longer than the auto-switch waits before it leaves a silent mic (8 s):
    // opening the mic again starts that wait over, and must not prevent it.
    private static readonly TimeSpan FirstBackOff = TimeSpan.FromSeconds(10);
    private const int MaxRestarts = 4; // after 1, 10, 20 and 40 s

    /// <summary>Data for this long after a restart means it is healthy again.</summary>
    private static readonly TimeSpan SettledAfter = TimeSpan.FromSeconds(10);

    // An exclusive stream proves itself in its first seconds. Later the rate
    // is no longer meaningful (the PC may have slept in between).
    private static readonly TimeSpan ExclusiveTrialStart = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ExclusiveTrialEnd = TimeSpan.FromSeconds(6);

    private int restarts;
    private int failures;

    /// <summary>Restarts did not help and the mic still delivers nothing.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>Starts from scratch: another mic, or the user or a device change asks for a new attempt.</summary>
    public void Reset()
    {
        restarts = 0;
        failures = 0;
        GaveUp = false;
    }

    /// <summary>Call about once a second while the engine runs; the caller carries out the verdict.</summary>
    public CaptureVerdict Check(CaptureFlow flow)
    {
        if (flow.Exclusive && flow.Running >= ExclusiveTrialStart)
        {
            bool nothing = flow.Bytes == 0 && flow.Running >= OpeningLimit; // a mic that was just reset may need a moment
            bool wrongRate = flow.Running <= ExclusiveTrialEnd && flow.Rate is < 0.5 or > 1.5;
            if (nothing || wrongRate) return CaptureVerdict.RestartShared;
        }

        if (flow.Bytes > 0 && flow.SinceData <= RunningLimit)
        {
            if (flow.Running >= SettledAfter) Reset();
            return CaptureVerdict.Fine;
        }

        var limit = restarts > 0 ? FirstBackOff * (1 << (restarts - 1))
            : flow.Bytes > 0 ? RunningLimit
            : OpeningLimit;
        if (flow.SinceData <= limit || GaveUp) return CaptureVerdict.Fine;
        if (restarts == MaxRestarts)
        {
            GaveUp = true;
            return CaptureVerdict.GiveUp;
        }
        restarts++;
        return CaptureVerdict.Restart;
    }

    /// <summary>
    /// How long to wait before the next attempt when the mic could not be
    /// opened at all, e.g. while another app holds it exclusively: 5 s, then
    /// longer each time, up to 30 s. An attempt costs little, so it never gives up.
    /// </summary>
    public TimeSpan NextRetryDelay() =>
        TimeSpan.FromSeconds(Math.Min(30, 5 * (1 << Math.Min(failures++, 3))));
}
