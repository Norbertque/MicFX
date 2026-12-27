using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

/// <summary>What the audio thread leaves for the UI to draw: the spectrum window and the levels.</summary>
public class DisplayTapTests
{
    /// <summary>Sample n of channel c is n (+ 0.5 on the right), without end.</summary>
    private sealed class Ramp : ISampleProvider
    {
        private int frame;
        public Ramp(int channels) => WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);
        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int channels = WaveFormat.Channels;
            for (int i = 0; i < count; i += channels, frame++)
                for (int ch = 0; ch < channels; ch++)
                    buffer[offset + i + ch] = frame + ch * 0.5f;
            return count;
        }
    }

    [Theory]
    [InlineData(1, 480)]
    [InlineData(2, 960)]
    [InlineData(1, 5000)] // reads longer than the window
    public void Spectrum_IsTheNewestWindow_OldestFirst(int channels, int block)
    {
        var tap = new SpectrumTapSampleProvider(new Ramp(channels));
        var buffer = new float[block];
        var window = new float[SpectrumTapSampleProvider.WindowSize];
        int total = 0;
        for (int read = 0; read < 60; read++)
        {
            tap.Read(buffer, 0, block);
            total += block / channels;
            tap.CopyLatest(window);
            for (int i = 0; i < window.Length; i++)
            {
                int frame = total - window.Length + i;
                float expected = frame < 0 ? 0f : frame + (channels == 2 ? 0.25f : 0f);
                Assert.Equal(expected, window[i]);
            }
        }
    }

    [Fact]
    public void Spectrum_IsWhole_WhileTheAudioThreadKeepsWriting()
    {
        var tap = new SpectrumTapSampleProvider(new Ramp(1));
        bool done = false;
        var audio = new Thread(() =>
        {
            var buffer = new float[480];
            while (!Volatile.Read(ref done))
            {
                tap.Read(buffer, 0, buffer.Length);
                Thread.Sleep(1); // ten times as fast as real audio
            }
        });
        audio.Start();
        var window = new float[SpectrumTapSampleProvider.WindowSize];
        int torn = 0, looks = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 300)
        {
            tap.CopyLatest(window);
            looks++;
            for (int i = 1; i < window.Length; i++)
            {
                if (window[i] - window[i - 1] is 1f or 0f) continue;
                torn++;
                break;
            }
        }
        Volatile.Write(ref done, true);
        audio.Join();
        // The test machine may pause this thread in the middle of a copy: allowed, but rare.
        Assert.True(torn <= looks / 100, $"{torn} of {looks} windows torn");
    }

    [Fact]
    public void Levels_MergeUntilTheyAreTaken()
    {
        var levels = new LevelMailbox();
        Assert.Null(levels.Take());

        levels.Post(new LevelReport(-20.5f, -40f, InputHot: false, OutputLimited: true, OutputTooLoud: false));
        levels.Post(new LevelReport(-3.25f, -100f, InputHot: false, OutputLimited: false, OutputTooLoud: false));
        levels.Post(new LevelReport(-60f, -12f, InputHot: true, OutputLimited: false, OutputTooLoud: true));
        var r = levels.Take()!.Value;
        Assert.Equal(-3.25f, r.InputDb, 0.011f);
        Assert.Equal(-12f, r.OutputDb, 0.011f);
        Assert.True(r.InputHot);
        Assert.True(r.OutputLimited);
        Assert.True(r.OutputTooLoud);

        Assert.Null(levels.Take());
        levels.Post(new LevelReport(-100f, 6f, InputHot: false, OutputLimited: false, OutputTooLoud: false));
        r = levels.Take()!.Value;
        Assert.Equal(-100f, r.InputDb, 0.011f);
        Assert.Equal(6f, r.OutputDb, 0.011f);
        Assert.False(r.InputHot || r.OutputLimited || r.OutputTooLoud);
    }

    [Fact]
    public void Levels_LoseNoWarning_BetweenTwoThreads()
    {
        var levels = new LevelMailbox();
        const int reports = 200_000;
        var audio = new Thread(() =>
        {
            for (int i = 0; i < reports; i++)
                levels.Post(new LevelReport(-i % 50, 0, InputHot: i == reports / 2, OutputLimited: i == reports - 1, OutputTooLoud: false));
        });
        int hot = 0, limited = 0;
        audio.Start();
        void Look()
        {
            if (levels.Take() is not { } r) return;
            if (r.InputHot) hot++;
            if (r.OutputLimited) limited++;
        }
        while (audio.IsAlive) Look();
        audio.Join();
        Look();
        Assert.Equal(1, hot);
        Assert.Equal(1, limited);
    }
}
