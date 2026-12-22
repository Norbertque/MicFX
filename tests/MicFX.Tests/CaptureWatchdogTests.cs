using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

/// <summary>
/// Plays the app's once-a-second check against microphones that behave in
/// different ways, on a simulated clock.
/// </summary>
public class CaptureWatchdogTests
{
    private const int BytesPerSecond = 48000 * 4;

    /// <summary>The engine and the UI timer around the watchdog, as MainWindow uses it.</summary>
    private sealed class Simulation
    {
        private readonly CaptureWatchdog watchdog = new();
        private CaptureMeter meter;
        private long now;
        private long openedAt;

        public List<(double At, CaptureVerdict Verdict)> Events { get; } = new();
        public bool Exclusive { get; private set; }
        public CaptureWatchdog Watchdog => watchdog;

        public Simulation(bool exclusive = false)
        {
            Exclusive = exclusive;
            meter = Open();
        }

        private CaptureMeter Open()
        {
            openedAt = now;
            return new CaptureMeter(BytesPerSecond, Exclusive, () => now);
        }

        /// <summary>Time passes, but neither the mic nor the check runs.</summary>
        public void Sleep(double seconds) => now += (long)(seconds * 1000);

        /// <param name="delivers">Relative data rate at (time since start, time since the stream was opened), in seconds.</param>
        public Simulation Run(double seconds, Func<double, double, double> delivers)
        {
            long end = now + (long)(seconds * 1000);
            while (now < end)
            {
                now += 10;
                double rate = delivers(now / 1000.0, (now - openedAt) / 1000.0);
                meter.Add((int)(BytesPerSecond / 100 * rate)); // NAudio reports empty looks too: Add(0)
                if (now % 1000 != 0) continue;
                var verdict = watchdog.Check(meter.Read());
                if (verdict == CaptureVerdict.Fine) continue;
                Events.Add((now / 1000.0, verdict));
                if (verdict == CaptureVerdict.RestartShared) Exclusive = false;
                if (verdict != CaptureVerdict.GiveUp) meter = Open();
            }
            return this;
        }
    }

    [Fact]
    public void HealthyMic_IsLeftAlone()
    {
        // A muted mic is the same: the watchdog sees bytes, never what is in them.
        Assert.Empty(new Simulation().Run(600, (_, _) => 1).Events);
        Assert.Empty(new Simulation(exclusive: true).Run(600, (_, _) => 1).Events);
    }

    [Fact]
    public void StreamThatGoesQuiet_IsReopenedWithinTwoSeconds()
    {
        // Dead after 20.3 s until it is opened again.
        var sim = new Simulation().Run(60, (t, open) => t < 20.3 || open < t ? 1 : 0);
        var (at, verdict) = Assert.Single(sim.Events);
        Assert.Equal(CaptureVerdict.Restart, verdict);
        Assert.InRange(at, 21.3, 22.4);
    }

    [Fact]
    public void ShortHiccup_IsNotARestart()
    {
        Assert.Empty(new Simulation().Run(60, (t, _) => t % 10 is > 5 and < 5.9 ? 0 : 1).Events);
    }

    [Fact]
    public void SlowStarter_GetsTheTimeItNeeds()
    {
        // A Bluetooth headset opening its microphone link.
        Assert.Empty(new Simulation().Run(60, (_, open) => open > 2.5 ? 1 : 0).Events);
        // Slower still: one restart, then enough time.
        Assert.Single(new Simulation().Run(60, (_, open) => open > 6 ? 1 : 0).Events);
    }

    [Fact]
    public void MicThatNeverDelivers_IsNotRestartedForever()
    {
        var sim = new Simulation().Run(3600, (_, _) => 0);
        Assert.Equal(4, sim.Events.Count(e => e.Verdict == CaptureVerdict.Restart));
        Assert.Equal(CaptureVerdict.GiveUp, sim.Events[^1].Verdict);
        Assert.Single(sim.Events, e => e.Verdict == CaptureVerdict.GiveUp);
        Assert.InRange(sim.Events[^1].At, 100, 240);
        Assert.True(sim.Watchdog.GaveUp);

        // Each wait is longer than the one before.
        var gaps = sim.Events.Zip(sim.Events.Skip(1), (a, b) => b.At - a.At).ToList();
        Assert.True(gaps.SequenceEqual(gaps.Order()));
    }

    [Fact]
    public void RestartsLeaveTheAutoSwitchTimeToLeaveASilentMic()
    {
        // Opening a mic restarts the 8 s after which the auto-switch hands
        // back, so the second restart must come later than that.
        var sim = new Simulation().Run(30, (t, _) => t < 5 ? 1 : 0);
        Assert.True(sim.Events[1].At - sim.Events[0].At > 9, "Second restart too early");
    }

    [Fact]
    public void AfterGivingUp_AMicThatComesBack_IsWatchedLikeNew()
    {
        // Its app was closed for ten minutes; then it runs until 1000 s.
        var sim = new Simulation().Run(1010, (t, _) => t is < 10 or (> 600 and < 1000) ? 1 : 0);
        Assert.False(sim.Watchdog.GaveUp);
        Assert.InRange(sim.Events[^1].At, 1001, 1002.5);
        Assert.Equal(CaptureVerdict.Restart, sim.Events[^1].Verdict);
    }

    [Fact]
    public void MicThatDiesAfterEveryRestart_BacksOffToo()
    {
        var sim = new Simulation().Run(3600, (_, open) => open < 2 ? 1 : 0);
        Assert.InRange(sim.Events.Count, 2, 5);
    }

    [Theory]
    [InlineData(0)]    // opens, but nothing ever comes
    [InlineData(0.3)]  // most buffers missed
    [InlineData(2)]    // every buffer read twice
    public void ExclusiveStreamThatDoesNotWork_FallsBackToSharedOnce(double rate)
    {
        var sim = new Simulation(exclusive: true);
        sim.Run(1, (_, _) => rate);
        sim.Run(4, (_, _) => sim.Exclusive ? rate : 1);
        sim.Run(600, (_, _) => 1);
        var (at, verdict) = Assert.Single(sim.Events);
        Assert.Equal(CaptureVerdict.RestartShared, verdict);
        Assert.InRange(at, 1, rate == 0 ? 4 : 2);
        Assert.False(sim.Exclusive);
    }

    [Fact]
    public void ExclusiveStream_KeepsItsModeWhenTheMicTakesAMomentToOpen()
    {
        var sim = new Simulation(exclusive: true).Run(60, (_, open) => open < 2.5 ? 0 : 1);
        Assert.Empty(sim.Events);
        Assert.True(sim.Exclusive);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(60)]
    public void ExclusiveStream_IsNotJudgedByTheTimeThePcSleeps(double before)
    {
        var sim = new Simulation(exclusive: true).Run(before, (_, _) => 1);
        sim.Sleep(3600);
        sim.Run(600, (_, _) => 1);
        Assert.Empty(sim.Events);
        Assert.True(sim.Exclusive);
    }

    [Fact]
    public void RetryDelay_GrowsToHalfAMinute_AndStartsOver()
    {
        var watchdog = new CaptureWatchdog();
        var delays = Enumerable.Range(0, 100).Select(_ => watchdog.NextRetryDelay().TotalSeconds).ToList();
        Assert.Equal(new double[] { 5, 10, 20, 30, 30 }, delays.Take(5));
        Assert.Equal(30, delays[^1]);
        watchdog.Reset();
        Assert.Equal(5, watchdog.NextRetryDelay().TotalSeconds);
    }

    [Fact]
    public void Meter_IgnoresEmptyLooks_AndMeasuresTheRateWithoutTheStartDelay()
    {
        long now = 1000;
        var meter = new CaptureMeter(BytesPerSecond, exclusive: false, () => now);
        for (int i = 0; i < 100; i++) { now += 10; meter.Add(0); }
        var flow = meter.Read();
        Assert.Equal(0, flow.Bytes);
        Assert.Equal(TimeSpan.FromSeconds(1), flow.SinceData);
        Assert.Equal(double.NaN, flow.Rate);

        for (int i = 0; i <= 100; i++) { now += 10; meter.Add(BytesPerSecond / 100); }
        flow = meter.Read();
        Assert.Equal(TimeSpan.Zero, flow.SinceData);
        Assert.Equal(1.0, flow.Rate, 0.001);
        Assert.False(flow.Exclusive);
    }
}
