using System.Reflection;
using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

public class AudioEngineTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed class FakeMic : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = new(48000, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable { add { } remove { } }
        public event EventHandler<StoppedEventArgs>? RecordingStopped { add { } remove { } }
        public void StartRecording() { }
        public void StopRecording() { }
        public void Dispose() { }
    }

    /// <summary>
    /// The window restarts an engine whose stream was lost. That flag outlived
    /// Stop, so MicFX went live again seconds after the user had stopped it.
    /// </summary>
    [Fact]
    public void Stop_ForgetsALostStream()
    {
        using var engine = new AudioEngine();
        var mic = new FakeMic();
        typeof(AudioEngine).GetField("capture", Private)!.SetValue(engine, mic);
        Exception? reported = null;
        engine.CaptureFailed += ex => reported = ex;

        typeof(AudioEngine).GetMethod("OnRecordingStopped", Private)!
            .Invoke(engine, new object[] { mic, new StoppedEventArgs(new IOException("gone")) });
        Assert.True(engine.CaptureLost);
        Assert.IsType<IOException>(reported);
        typeof(AudioEngine).GetProperty(nameof(AudioEngine.OutputLost))!.SetValue(engine, true);

        engine.Stop();
        Assert.False(engine.CaptureLost);
        Assert.False(engine.OutputLost);
    }
}
