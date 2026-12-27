using MicFX.Audio;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Xunit;

namespace MicFX.Tests;

/// <summary>What every stage of the voice chain owes the audio thread.</summary>
public class AudioThreadTests
{
    private static readonly float[] Voice = SyntheticVoice.AtPeak(SyntheticVoice.Sentences(2), -6);

    private static ISampleProvider At(int rate, int channels)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        return new Loop(format);
    }

    /// <summary>The voice over and over, two seconds of silence after each round.</summary>
    private sealed class Loop : ISampleProvider
    {
        private long at;
        public WaveFormat WaveFormat { get; }
        public Loop(WaveFormat format) => WaveFormat = format;

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++, at++)
            {
                long frame = at / WaveFormat.Channels % (2 * Voice.Length);
                buffer[offset + i] = frame < Voice.Length ? Voice[frame] : 0f;
            }
            return count;
        }
    }

    public static TheoryData<string> Stages => new()
    {
        "leveler", "gate", "equalizer", "suppressor", "input, mono", "input, stereo", "resampler", "buffer", "loudness guard"
    };

    private static (ISampleProvider Stage, Action<int> Poke) Create(string stage)
    {
        switch (stage)
        {
            case "leveler":
                var leveler = new CompressorSampleProvider(At(48000, 1));
                return (leveler, i => { leveler.Enabled = i % 50 < 40; leveler.SetAmount(i % 100); });
            case "gate":
                var gate = new NoiseGateSampleProvider(At(48000, 1));
                return (gate, i => gate.Enabled = i % 50 < 40);
            case "equalizer":
                var eq = new EqualizerSampleProvider(At(48000, 1), 10);
                return (eq, i => eq.SetGain(i % 10, i % 7 - 3));
            case "suppressor":
                var suppressor = new NoiseSuppressionSampleProvider(At(48000, 1));
                return (suppressor, i => suppressor.Enabled = i % 50 < 40);
            case "input, mono": return (new VoiceInputSampleProvider(At(48000, 1)), _ => { });
            case "input, stereo": return (new VoiceInputSampleProvider(At(48000, 2)), _ => { });
            case "resampler": return (new SincResamplingSampleProvider(At(44100, 2), 48000), _ => { });
            case "loudness guard":
                var level = new VolumeSampleProvider(At(48000, 2));
                return (new LoudnessGuardSampleProvider(level), i => level.Volume = i % 200 < 100 ? 4f : 0.5f);
            default:
                var buffer = new BufferedWaveProvider(new WaveFormat(44100, 16, 2)) { DiscardOnBufferOverflow = true };
                var chunk = new byte[441 * 4];
                buffer.AddSamples(chunk, 0, chunk.Length); // creates its storage; the capture thread does this
                return (new BufferedResamplingSampleProvider(buffer, 48000, 10), i =>
                {
                    if (i % 100 >= 5) buffer.AddSamples(chunk, 0, chunk.Length); // underruns now and then
                    if (i % 100 == 50) for (int k = 0; k < 10; k++) buffer.AddSamples(chunk, 0, chunk.Length);
                });
        }
    }

    /// <summary>A garbage collection stops the audio thread, so nothing may be allocated, not even when settings change.</summary>
    [Theory]
    [MemberData(nameof(Stages))]
    public void Read_AllocatesNothing_AndFillsTheBuffer(string stage)
    {
        var (provider, poke) = Create(stage);
        var block = new float[960];
        long allocated = 0;
        for (int i = 0; i < 1000; i++)
        {
            poke(i);
            int size = i % 3 == 0 ? 960 : i % 3 == 1 ? 480 : 226;
            long before = GC.GetAllocatedBytesForCurrentThread();
            int read = provider.Read(block, 0, size);
            if (i >= 20) allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            if (read != size) Assert.Fail($"{read} of {size} samples");
        }
        Assert.Equal(0, allocated);
    }

    [Theory]
    [MemberData(nameof(Stages))]
    public void Output_IsNeverDenormal(string stage)
    {
        var (provider, _) = Create(stage);
        switch (provider)
        {
            case CompressorSampleProvider p: p.Enabled = true; break;
            case NoiseGateSampleProvider p: p.Enabled = true; break;
            case NoiseSuppressionSampleProvider p: p.Enabled = true; break;
            case EqualizerSampleProvider p: for (int b = 0; b < 10; b++) p.SetGain(b, b % 2 == 0 ? 9 : -9); break;
        }
        var y = TestSignals.ReadAll(provider, 48000 * 12);
        Assert.Equal(48000 * 12, y.Length);
        Assert.DoesNotContain(y, v => v != 0f && Math.Abs(v) < 1.2e-38f);
    }
}
