using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

/// <summary>
/// NAudio's capture class let an error while stopping escape on its background
/// thread, which ends the process: in these tests that would be the test run.
/// </summary>
public class CaptureStreamTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private sealed class FakeStream : CaptureStream
    {
        public Exception? OpenError, CaptureError, HaltError;
        public Action? WhileCapturing;
        public int Released;
        public bool ReleasedWhileRunning;
        private volatile bool running;
        public readonly ManualResetEventSlim Capturing = new();

        protected override void Open()
        {
            if (OpenError != null) throw OpenError;
        }

        protected override void Capture()
        {
            running = true;
            Capturing.Set();
            WhileCapturing?.Invoke();
            if (CaptureError != null) throw CaptureError;
            while (!Stopping) Wake.WaitOne();
        }

        protected override void Halt()
        {
            Thread.Sleep(20); // so that a Dispose which does not wait is caught
            running = false;
            if (HaltError != null) throw HaltError;
        }

        protected override void Release()
        {
            Released++;
            ReleasedWhileRunning |= running;
        }

        public void Send(int bytes)
        {
            PacketBuffer(bytes);
            PassOn(bytes);
        }
    }

    private static COMException ServiceStopped() => new("0x88890010", unchecked((int)0x88890010));

    private static BlockingCollection<StoppedEventArgs> Listen(CaptureStream stream)
    {
        var stops = new BlockingCollection<StoppedEventArgs>();
        stream.RecordingStopped += (_, e) => stops.Add(e);
        return stops;
    }

    private static StoppedEventArgs TheOnlyStop(BlockingCollection<StoppedEventArgs> stops)
    {
        Assert.True(stops.TryTake(out var first, Soon), "the end of the stream was not reported");
        Assert.False(stops.TryTake(out _, 100), "the end of the stream was reported twice");
        return first!;
    }

    [Fact]
    public void ServiceStops_WhileReadingAndStopping_IsReportedOnce()
    {
        var reading = new IOException("reading");
        using var stream = new FakeStream { CaptureError = reading, HaltError = ServiceStopped() };
        var stops = Listen(stream);
        stream.StartRecording();
        Assert.Same(reading, TheOnlyStop(stops).Exception);
    }

    [Fact]
    public void AnErrorOnlyWhileStopping_IsReported()
    {
        using var stream = new FakeStream { HaltError = ServiceStopped() };
        var stops = Listen(stream);
        stream.StartRecording();
        stream.StopRecording();
        Assert.Same(stream.HaltError, TheOnlyStop(stops).Exception);
    }

    [Fact]
    public void AnOrdinaryStop_HasNoError()
    {
        using var stream = new FakeStream();
        var stops = Listen(stream);
        stream.StartRecording();
        stream.StopRecording();
        Assert.Null(TheOnlyStop(stops).Exception);
    }

    [Fact]
    public void AFailedOpen_GoesToTheCaller_AndLetsGoOfTheDevice()
    {
        var stream = new FakeStream { OpenError = ServiceStopped() };
        var stops = Listen(stream);
        Assert.Same(stream.OpenError, Assert.Throws<COMException>(stream.StartRecording));
        Assert.Equal(1, stream.Released);
        Assert.False(stops.TryTake(out _, 100));
        stream.Dispose();
        stream.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispose_WaitsForTheThread_AndMayComeTwice(bool failing)
    {
        for (int i = 0; i < 20; i++)
        {
            var stream = new FakeStream();
            if (failing) stream.CaptureError = stream.HaltError = ServiceStopped();
            stream.StartRecording();
            if (i % 2 == 0) stream.Capturing.Wait(Soon); // or as early as it gets
            stream.Dispose();
            stream.Dispose();
            stream.StopRecording();
            Assert.Equal(1, stream.Released);
            Assert.False(stream.ReleasedWhileRunning);
            Assert.Throws<ObjectDisposedException>(stream.StartRecording);
        }
    }

    private static FakeStream CreateWith(SynchronizationContext? context)
    {
        var previous = SynchronizationContext.Current; // the test runner has one too
        SynchronizationContext.SetSynchronizationContext(context);
        try { return new FakeStream { CaptureError = ServiceStopped() }; }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void Dispose_FromTheStreamsOwnEvent_DoesNotWaitForItself()
    {
        var stream = CreateWith(null); // so that the event comes on the stream's own thread
        using var closed = new ManualResetEventSlim();
        stream.RecordingStopped += (_, _) =>
        {
            stream.Dispose();
            closed.Set();
        };
        stream.StartRecording();
        Assert.True(closed.Wait(Soon));
        Assert.Equal(1, stream.Released);
        Assert.False(stream.ReleasedWhileRunning);
    }

    [Fact]
    public void Dispose_WithoutStart()
    {
        var stream = new FakeStream();
        stream.Dispose();
        stream.Dispose();
    }

    private sealed class RecordingContext : SynchronizationContext
    {
        public readonly BlockingCollection<Action> Posted = new();
        public override void Post(SendOrPostCallback d, object? state) => Posted.Add(() => d(state));
    }

    [Fact]
    public void TheEnd_IsReportedWhereTheStreamWasCreated()
    {
        var context = new RecordingContext();
        var stream = CreateWith(context);
        var stops = Listen(stream);
        stream.StartRecording();
        Assert.True(context.Posted.TryTake(out var report, Soon));
        Assert.Empty(stops); // not on the capture thread
        report!();
        Assert.Same(stream.CaptureError, TheOnlyStop(stops).Exception);
        stream.Dispose();
    }

    [Fact]
    public void Packets_AreCountedRight_AndCostNoMemory()
    {
        using var stream = new FakeStream();
        long received = 0, allocated = -1;
        stream.DataAvailable += (_, e) =>
        {
            Assert.True(e.Buffer.Length >= e.BytesRecorded);
            received += e.BytesRecorded;
        };
        stream.WhileCapturing = () =>
        {
            stream.Send(1920);
            stream.Send(3840); // a larger one, then the usual size again
            stream.Send(1920);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) stream.Send(1920);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        };
        var stops = Listen(stream);
        stream.StartRecording();
        stream.StopRecording();
        Assert.Null(TheOnlyStop(stops).Exception);
        Assert.Equal(1920 + 3840 + 1920 + 1000 * 1920, received);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void DeviceErrors_AreNamed()
    {
        Assert.Contains("disconnected", AudioDevices.Describe(new COMException("0x88890004", unchecked((int)0x88890004))));
        Assert.Contains("audio service", AudioDevices.Describe(ServiceStopped()));
        Assert.Equal("something else", AudioDevices.Describe(new IOException("something else")));
    }
}
