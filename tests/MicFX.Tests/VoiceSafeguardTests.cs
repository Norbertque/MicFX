using MicFX.Audio;
using Xunit;

namespace MicFX.Tests;

/// <summary>The decision when to prefer RNNoise's output, driven with made-up levels.</summary>
public class VoiceSafeguardTests
{
    private const float Talker = -30f;

    /// <summary>A safeguard that has heard clear speech at this level.</summary>
    private static VoiceSafeguard AfterSpeech(float level = Talker)
    {
        var guard = new VoiceSafeguard();
        for (int n = 0; n < 300; n++)
        {
            guard.Follow(level, level - 0.5f, snrDb: 25f);
            Assert.Equal(0f, guard.SecondOpinion(level - 0.5f, level - 1f, probability: 1f)); // both agree
        }
        Assert.True(guard.ClearSpeech);
        Assert.Equal(level, guard.TalkerLevelDb, 0.01f);
        return guard;
    }

    /// <summary>The share of RNNoise's output after some frames of the same.</summary>
    private static float Share(VoiceSafeguard guard, int frames, float before, float after, float other, float probability)
    {
        float share = 0f;
        for (int n = 0; n < frames; n++)
        {
            guard.Follow(before, after, snrDb: -10f);
            share = guard.SecondOpinion(after, other, probability);
        }
        return share;
    }

    [Fact]
    public void LaughterThatTheModelRemoves_ComesFromTheOther()
    {
        // As loud as the talker, RNNoise keeps it, DeepFilterNet3 cuts it by 20 dB.
        var guard = AfterSpeech();
        Assert.Equal(0.6f, Share(guard, 1, Talker, Talker - 20f, Talker - 1f, 0.95f), 0.001f);
        Assert.InRange(Share(guard, 4, Talker, Talker - 20f, Talker - 1f, 0.95f), 0.98f, 1f);

        // Afterwards it goes back slowly, and all the way.
        float after = Share(guard, 1, Talker, Talker - 1f, Talker - 1f, 0.95f);
        Assert.InRange(after, 0.8f, 0.9f);
        Assert.Equal(0f, Share(guard, 60, Talker, Talker - 1f, Talker - 1f, 0.95f));
        Assert.False(guard.NeedsSecondOpinion(0.5f));
    }

    [Theory]
    [InlineData(-20f, -1f, 0.7f)]    // RNNoise is not sure
    [InlineData(-20f, -14.5f, 1f)]   // both cut it about as far
    [InlineData(-40f, -15f, 1f)]     // far quieter than the talker: noise or somebody in the background
    public void OtherwiseTheModelKeepsItsSay(float afterRelative, float otherRelative, float probability)
    {
        var guard = AfterSpeech();
        Assert.Equal(0f, Share(guard, 50, Talker, Talker + afterRelative, Talker + otherRelative, probability));
    }

    [Fact]
    public void WithoutAKnownTalker_NothingIsMixedIn()
    {
        var guard = new VoiceSafeguard();
        Assert.True(float.IsNaN(guard.TalkerLevelDb));
        Assert.False(guard.NeedsSecondOpinion(1f));
        Assert.Equal(0f, Share(guard, 50, -20f, -60f, -21f, 1f));
        Assert.Equal(0f, guard.KeepLoudVoice(-20f, -60f));
    }

    [Fact]
    public void Reset_ForgetsTheTalker()
    {
        var guard = AfterSpeech();
        Share(guard, 4, Talker, Talker - 20f, Talker - 1f, 1f);
        guard.Reset();
        Assert.True(float.IsNaN(guard.TalkerLevelDb));
        Assert.Equal(0f, guard.Active);
        Assert.False(guard.ClearSpeech);
    }

    [Fact]
    public void WithoutRnNoise_LoudSoundsAreCutBySixDecibelsAtMost()
    {
        var guard = AfterSpeech();
        float share = 0f;
        for (int n = 0; n < 40; n++)
        {
            guard.Follow(Talker + 10f, Talker - 40f, snrDb: -10f);
            share = guard.KeepLoudVoice(Talker + 10f, Talker - 40f);
        }
        Assert.InRange(share, 0.49f, 0.5f);

        // Knocks after a pause are over before the 120 ms are.
        guard = AfterSpeech();
        for (int n = 0; n < 12; n++) guard.Follow(Talker - 30f, Talker - 70f, snrDb: -10f);
        for (int n = 0; n < 40; n++)
        {
            float level = n % 12 < 6 ? Talker + 10f : Talker - 30f;
            guard.Follow(level, level - 40f, snrDb: -10f);
            Assert.Equal(0f, guard.KeepLoudVoice(level, level - 40f));
        }
    }

    [Fact]
    public void SpeechScore_NeedsBothModelsAndMoreThanOneFrame()
    {
        Assert.Equal(0.7f, DeepFilterNetDenoiser.SpeechScore(20f, 0f, 1f), 0.001f);
        Assert.Equal(0.1f, DeepFilterNetDenoiser.SpeechScore(20f, 0f, 0.1f), 0.001f);   // a click for RNNoise
        Assert.Equal(0.2f, DeepFilterNetDenoiser.SpeechScore(-15f, 0.6f, 1f), 0.001f);  // first frame of the safeguard
        Assert.Equal(0.68f, DeepFilterNetDenoiser.SpeechScore(-15f, 0.84f, 1f), 0.001f);
        Assert.Equal(0f, DeepFilterNetDenoiser.SpeechScore(-15f, 0f, 1f), 0.001f);
        Assert.Equal(1f, DeepFilterNetDenoiser.SpeechScore(35f, 1f, 1f), 0.001f);
    }
}
