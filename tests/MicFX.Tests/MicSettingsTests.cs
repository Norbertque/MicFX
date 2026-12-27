using MicFX.Audio;
using MicFX.Models;
using Xunit;

namespace MicFX.Tests;

/// <summary>Each mic has its own settings, and the window's controls always belong to the live one.</summary>
public class MicSettingsTests
{
    private readonly AppSettings settings = new() { PreferredInputDeviceId = "vr" };
    private readonly List<(string Name, bool Asked)> shows = new();
    private Profile window = Sound(1.0f, ai: false); // stands in for the controls
    private MicSettings mics;

    public MicSettingsTests() => mics = Load();

    private static Profile Sound(float gain, bool ai, string? model = null) => new()
    {
        MicGain = gain, AiVoiceEnabled = ai, AiVoiceModelPath = model, AiVoiceIndexPath = "", AiVoicePitch = 0, AiVoiceIndexRate = 0.75f,
    };

    private MicSettings Load()
    {
        var m = new MicSettings(settings, () => window.Copy(""), (p, asked) =>
        {
            shows.Add((p.Name, asked));
            var before = window;
            window = p.Copy("");
            // As the window does with what an old profile does not say.
            window.AiVoiceEnabled ??= before.AiVoiceEnabled;
            window.AiVoicePitch ??= before.AiVoicePitch;
            window.AiVoiceIndexRate ??= before.AiVoiceIndexRate;
            window.AiVoiceModelPath ??= before.AiVoiceModelPath;
            window.AiVoiceIndexPath ??= before.AiVoiceIndexPath;
            window.EqGainsDb = EqualizerSampleProvider.MapGains(window.EqGainsDb, before.EqGainsDb.Length);
        });
        m.Start();
        return m;
    }

    private void AddProfile(string name, float gain) => settings.Profiles.Add(Sound(gain, ai: false).Copy(name));

    [Fact]
    public void AfterTheUpdate_BothMicsSoundAsBefore()
    {
        settings.MainMicSound = settings.AutoSwitchMicSound = null;
        AddProfile("Voice", 1.3f);
        settings.ActiveProfile = "Voice";
        window = Sound(1.4f, ai: false); // changed since the profile was applied
        mics = Load();

        Assert.Equal(MicChoice.Main, mics.Live);
        Assert.Equal("Voice", mics.ProfileOf(MicChoice.Main));
        Assert.Equal("Voice", mics.ProfileOf(MicChoice.AutoSwitch));
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(1.4f, window.MicGain);
        mics.SwitchTo(MicChoice.Main);
        Assert.Equal(1.4f, window.MicGain);
    }

    [Fact]
    public void ChangesStayWithTheMicTheyWereMadeFor()
    {
        window.MicGain = 0.5f;
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(1.0f, window.MicGain); // what it started with, not what the main mic was changed to
        window.MicGain = 1.8f;
        window.GateEnabled = true;
        window.EqGainsDb[3] = 6;
        mics.SwitchTo(MicChoice.Main);
        Assert.Equal((0.5f, false, 0f), (window.MicGain, window.GateEnabled, window.EqGainsDb[3]));
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal((1.8f, true, 6f), (window.MicGain, window.GateEnabled, window.EqGainsDb[3]));
    }

    [Fact]
    public void RestartingTheSameMic_ChangesNothing()
    {
        window.MicGain = 0.5f;
        mics.SwitchTo(MicChoice.Main);
        Assert.Empty(shows);
        Assert.Equal(0.5f, window.MicGain);
    }

    [Fact]
    public void SwitchingOpensNoDialogs_ChoosingAProfileMay()
    {
        AddProfile("Voice", 1.3f);
        mics.SwitchTo(MicChoice.AutoSwitch);
        mics.Choose(MicChoice.AutoSwitch, "Voice");
        Assert.Equal(new[] { ("", false), ("Voice", true) }, shows);
    }

    [Fact]
    public void AProfileForTheOtherMic_WaitsForItsTurn()
    {
        AddProfile("VR", 1.7f);
        window.MicGain = 0.6f;
        mics.Choose(MicChoice.AutoSwitch, "VR");
        Assert.Empty(shows);
        Assert.Equal(0.6f, window.MicGain);
        Assert.Equal("", mics.ProfileOf(MicChoice.Main));
        Assert.Equal("VR", mics.ProfileOf(MicChoice.AutoSwitch));

        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(1.7f, window.MicGain);
        Assert.Equal("VR", settings.ActiveProfile);
        mics.SwitchTo(MicChoice.Main);
        Assert.Equal(0.6f, window.MicGain);
        Assert.Null(settings.ActiveProfile);
    }

    [Fact]
    public void ChangingTheMic_DoesNotChangeTheProfile()
    {
        AddProfile("Voice", 1.3f);
        mics.Choose(MicChoice.Main, "Voice");
        window.MicGain = 0.2f;
        window.EqGainsDb[0] = 9;
        mics.Keep();
        Assert.Equal(1.3f, settings.Profiles[0].MicGain);
        Assert.Equal(0f, settings.Profiles[0].EqGainsDb[0]);
        Assert.Equal("Voice", mics.ProfileOf(MicChoice.Main));
    }

    [Theory]
    [InlineData(false, 1.1f)] // still as the profile was: follows
    [InlineData(true, 0.9f)]  // changed on that mic: stays
    public void SavingASharedProfile(bool changed, float expected)
    {
        AddProfile("Both", 1.3f);
        mics.Choose(MicChoice.Main, "Both");
        mics.Choose(MicChoice.AutoSwitch, "Both");
        mics.SwitchTo(MicChoice.AutoSwitch); // it has been on once: read back from the controls
        if (changed) window.MicGain = 0.9f;
        mics.SwitchTo(MicChoice.Main);

        window.MicGain = 1.1f;
        mics.Save("Both");
        Assert.Equal(1.1f, settings.Profiles.Single().MicGain);
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(expected, window.MicGain);
        Assert.Equal("Both", mics.ProfileOf(MicChoice.AutoSwitch));
    }

    [Fact]
    public void ASharedProfileFromBeforeTheAiVoice_WithAnotherNumberOfBands_StillCountsAsUnchanged()
    {
        window = Sound(1, ai: false);
        window.EqGainsDb = new float[14];
        settings.Profiles.Add(new Profile { Name = "Old", MicGain = 1.3f, EqGainsDb = new float[] { 3, 1, 0, 0, -2, 0, 0, 1, 2, 4 } });
        mics.Choose(MicChoice.AutoSwitch, "Old");
        mics.Choose(MicChoice.Main, "Old");
        mics.SwitchTo(MicChoice.AutoSwitch);
        mics.SwitchTo(MicChoice.Main);
        window.MicGain = 0.8f;
        mics.Save("Old");
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(0.8f, window.MicGain);
    }

    [Fact]
    public void SavingUnderANewName_GivesItToTheLiveMicOnly()
    {
        mics.SwitchTo(MicChoice.AutoSwitch);
        window.MicGain = 1.6f;
        mics.Save("VR");
        Assert.Equal("VR", mics.ProfileOf(MicChoice.AutoSwitch));
        Assert.Equal("", mics.ProfileOf(MicChoice.Main));
        window.MicGain = 0.1f; // the saved profile must not share anything with the mic
        window.EqGainsDb[2] = 5;
        mics.Keep();
        Assert.Equal((1.6f, 0f), (settings.Profiles.Single().MicGain, settings.Profiles.Single().EqGainsDb[2]));
    }

    [Fact]
    public void DeletingAProfile_LeavesTheSettingsWithTheMics()
    {
        AddProfile("Both", 1.3f);
        mics.Choose(MicChoice.Main, "Both");
        mics.Choose(MicChoice.AutoSwitch, "Both");
        mics.Delete("Both");
        Assert.Empty(settings.Profiles);
        Assert.Equal("", mics.ProfileOf(MicChoice.Main));
        Assert.Equal("", mics.ProfileOf(MicChoice.AutoSwitch));
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(1.3f, window.MicGain);
        Assert.Null(settings.ActiveProfile);
    }

    [Fact]
    public void NoProfile_KeepsTheSettings()
    {
        AddProfile("Voice", 1.3f);
        mics.Choose(MicChoice.Main, "Voice");
        mics.Choose(MicChoice.Main, "");
        Assert.Equal(1.3f, window.MicGain);
        Assert.Equal("", mics.ProfileOf(MicChoice.Main));
    }

    [Fact]
    public void AnOldProfileForTheOtherMic_LeavesThatMicsAiVoiceAlone()
    {
        window = Sound(1, ai: true, @"C:\voices\main.onnx");
        mics.SwitchTo(MicChoice.AutoSwitch);
        window = Sound(1, ai: true, @"C:\voices\vr.onnx");
        window.AiVoicePitch = 5;
        mics.SwitchTo(MicChoice.Main);
        settings.Profiles.Add(new Profile { Name = "Old", MicGain = 0.4f }); // says nothing about the AI voice
        mics.Choose(MicChoice.AutoSwitch, "Old");
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(0.4f, window.MicGain);
        Assert.Equal((true, @"C:\voices\vr.onnx", 5f), (window.AiVoiceEnabled, window.AiVoiceModelPath, window.AiVoicePitch));
    }

    [Fact]
    public void AMicAddedLater_StartsWithTheMainMicsSettingsOfThatMoment()
    {
        settings.PreferredInputDeviceId = null;
        settings.MainMicSound = settings.AutoSwitchMicSound = null;
        mics = Load();
        Assert.Null(settings.AutoSwitchMicSound);
        window.MicGain = 0.7f;
        mics.AddAutoSwitchMic();
        window.MicGain = 0.3f;
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(0.7f, window.MicGain);
    }

    [Fact]
    public void ClosedWhileTheSecondMicRan_StartsWithEveryMicsSettings()
    {
        string path = Path.Combine(Path.GetTempPath(), $"micfx-{Guid.NewGuid():N}.json");
        try
        {
            AddProfile("VR", 1.7f);
            window.MicGain = 0.6f;
            mics.Choose(MicChoice.AutoSwitch, "VR");
            mics.SwitchTo(MicChoice.AutoSwitch);
            window.GateEnabled = true;
            mics.Keep();
            Assert.True(settings.Save(path));

            var loaded = AppSettings.Load(path);
            shows.Clear();
            var again = new MicSettings(loaded, () => window.Copy(""), (p, _) => { shows.Add((p.Name, false)); window = p.Copy(""); });
            again.Start();
            Assert.Equal(MicChoice.AutoSwitch, again.Live);
            Assert.Equal("VR", again.ProfileOf(MicChoice.AutoSwitch));
            again.SwitchTo(MicChoice.Main); // the headset is off now
            Assert.Equal((0.6f, false), (window.MicGain, window.GateEnabled));
            again.SwitchTo(MicChoice.AutoSwitch);
            Assert.Equal((1.7f, true), (window.MicGain, window.GateEnabled));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AProfileThatIsGoneFromTheFile_IsForgotten()
    {
        settings.ActiveProfile = "Gone";
        settings.AutoSwitchMicSound = Sound(1.2f, ai: false).Copy("Gone too");
        mics = Load();
        Assert.Equal("", mics.ProfileOf(MicChoice.Main));
        Assert.Equal("", mics.ProfileOf(MicChoice.AutoSwitch));
        mics.SwitchTo(MicChoice.AutoSwitch);
        Assert.Equal(1.2f, window.MicGain);
    }
}
