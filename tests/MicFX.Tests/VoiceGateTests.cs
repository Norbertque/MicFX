using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

public class VoiceGateTests
{
    private const int Frame = 480;

    private static float[] Ones(int channels) => Enumerable.Repeat(1f, Frame * channels).ToArray();

    [Fact]
    public void StartsClosed_OpensWithinAttack()
    {
        var gate = new VoiceGate(48000, 1, openThreshold: 0.5f, closeThreshold: 0.5f, attackMs: 5f);
        gate.Reset();
        var f = Ones(1);
        gate.ProcessFrame(f, 0, Frame, 0.9f);
        Assert.True(f[0] < 0.01f, $"first sample {f[0]}"); // ramps up from closed (one step in)...
        Assert.Equal(1f, f[240], 3);                        // ...fully open after 5 ms (240 samples)
        Assert.Equal(1f, f[Frame - 1], 6);
    }

    [Fact]
    public void HoldsOpenThroughShortPauses_ThenReleases()
    {
        var gate = new VoiceGate(48000, 1, openThreshold: 0.5f, closeThreshold: 0.5f, holdMs: 300, releaseMs: 80f);
        gate.Reset();
        for (int i = 0; i < 5; i++) gate.ProcessFrame(Ones(1), 0, Frame, 0.9f);

        for (int i = 0; i < 30; i++)                // 300 ms of non-speech: still held open
        {
            var f = Ones(1);
            gate.ProcessFrame(f, 0, Frame, 0.1f);
            Assert.Equal(1f, f[Frame - 1], 6);
        }
        for (int i = 0; i < 12; i++) gate.ProcessFrame(Ones(1), 0, Frame, 0.1f); // > 80 ms release
        var closed = Ones(1);
        gate.ProcessFrame(closed, 0, Frame, 0.1f);
        Assert.All(closed, v => Assert.Equal(0f, v));
    }

    [Fact]
    public void GainNeverOvershoots_AndChannelsStayLinked()
    {
        var gate = new VoiceGate(48000, 2, openThreshold: 0.5f, closeThreshold: 0.3f);
        gate.Reset();
        var rng = new Random(3);
        for (int i = 0; i < 400; i++)
        {
            var f = Ones(2);
            gate.ProcessFrame(f, 0, Frame, (float)rng.NextDouble());
            for (int s = 0; s < Frame; s++)
            {
                Assert.InRange(f[2 * s], 0f, 1f);
                Assert.Equal(f[2 * s], f[2 * s + 1]);
            }
        }
    }

    [Fact]
    public void OpensAtOneScore_StaysOpenAtALowerOne()
    {
        var gate = new VoiceGate(48000, 1, openThreshold: 0.6f, closeThreshold: 0.3f, holdMs: 100);
        float Play(float score, int frames)
        {
            for (int i = 0; i < frames; i++) gate.ProcessFrame(Ones(1), 0, Frame, score);
            return gate.Gain;
        }

        Assert.Equal(0f, Play(0.45f, 50));   // between the two: does not open it
        Assert.Equal(1f, Play(0.65f, 1));
        Assert.Equal(1f, Play(0.45f, 200));  // but keeps it open
        Assert.Equal(1f, Play(0.2f, 10));    // hold
        Assert.Equal(0f, Play(0.2f, 10));    // released
        Assert.Equal(0f, Play(0.45f, 50));   // and closed again, it takes the higher score
        Assert.Throws<ArgumentException>(() => new VoiceGate(48000, 1, openThreshold: 0.3f, closeThreshold: 0.6f));
    }

    [Fact]
    public void Bypassed_PassesEverything_AndSwitchesWithoutAStep()
    {
        var gate = new VoiceGate(48000, 1, openThreshold: 0.6f, closeThreshold: 0.3f, holdMs: 100);
        gate.Reset(open: true);
        var all = new List<float>();
        void Play(bool bypass, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                var f = Ones(1);
                gate.ProcessFrame(f, 0, Frame, 0.1f, bypass);
                all.AddRange(f);
            }
        }

        Play(bypass: true, 5);
        Assert.All(all, v => Assert.Equal(1f, v));
        Play(bypass: false, 20);
        Assert.Equal(0f, all[^1]);
        Play(bypass: true, 5);
        Assert.Equal(1f, all[^1]);
        for (int i = 1; i < all.Count; i++) Assert.True(Math.Abs(all[i] - all[i - 1]) < 0.005f);
    }
}
