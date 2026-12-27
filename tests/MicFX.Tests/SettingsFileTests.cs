using System.Text.Json;
using MicFX.Models;
using Xunit;

namespace MicFX.Tests;

/// <summary>Settings on disk: saving must never leave a half-written file, and a damaged one must never wipe the settings.</summary>
public sealed class SettingsFileTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "micfx-settings-" + Guid.NewGuid().ToString("N"));

    private string File_ => Path.Combine(dir, "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private static AppSettings Sample(float gain)
    {
        var s = new AppSettings { MicGain = gain, AccentColor = "#3FB8AF" };
        s.Profiles.Add(new Profile { Name = "Discord" });
        return s;
    }

    [Fact]
    public void FirstRun_LoadsDefaults_WithNothingToReport()
    {
        var s = AppSettings.Load(File_);
        Assert.Equal(1f, s.MicGain);
        Assert.Null(s.LoadProblem);
    }

    [Fact]
    public void Save_CreatesTheFolder_AndRoundTrips()
    {
        Assert.True(Sample(1.5f).Save(File_));
        var s = AppSettings.Load(File_);
        Assert.Equal(1.5f, s.MicGain);
        Assert.Equal("Discord", Assert.Single(s.Profiles).Name);
        Assert.Null(s.LoadProblem);
    }

    [Theory]
    [InlineData("")]                               // power loss: created, never filled
    [InlineData("\0\0\0\0\0\0\0\0")]               // power loss: size written, data not
    [InlineData("{ \"MicGain\": 1.7, \"Profil")]   // cut off
    [InlineData("null")]
    public void DamagedFile_FallsBackToThePreviousSave_AndKeepsTheDamagedOne(string damaged)
    {
        var s = Sample(1.2f);
        s.Save(File_);
        s.MicGain = 1.3f;
        s.Save(File_);
        File.WriteAllText(File_, damaged);

        var loaded = AppSettings.Load(File_);

        Assert.Equal(1.2f, loaded.MicGain); // the save before the last one
        Assert.Equal("Discord", Assert.Single(loaded.Profiles).Name);
        Assert.NotNull(loaded.LoadProblem);
        Assert.Equal(damaged, File.ReadAllText(Path.Combine(dir, "settings.damaged.json")));

        // Saving again must not replace the good backup with anything damaged.
        loaded.MicGain = 0.7f;
        Assert.True(loaded.Save(File_));
        File.WriteAllText(File_, damaged);
        Assert.Equal("Discord", Assert.Single(AppSettings.Load(File_).Profiles).Name);
    }

    [Fact]
    public void DamagedFileWithoutABackup_StartsFresh_ButKeepsTheFile()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(File_, "{ broken");
        var s = AppSettings.Load(File_);
        Assert.Equal(1f, s.MicGain);
        Assert.NotNull(s.LoadProblem);
        s.Save(File_);
        Assert.Equal("{ broken", File.ReadAllText(Path.Combine(dir, "settings.damaged.json")));
        Assert.Null(AppSettings.Load(File_).LoadProblem);
    }

    [Fact]
    public void FailedSave_LeavesTheOldFileIntact()
    {
        var s = Sample(1.2f);
        Assert.True(s.Save(File_));
        string before = File.ReadAllText(File_);

        // The temp file cannot be written: the disk is full, for example.
        Directory.CreateDirectory(File_ + ".tmp");
        s.MicGain = 1.9f;
        Assert.False(s.Save(File_));
        Assert.Equal(before, File.ReadAllText(File_));

        Directory.Delete(File_ + ".tmp");
        Assert.True(s.Save(File_)); // and it is not mistaken for saved
        Assert.Equal(1.9f, AppSettings.Load(File_).MicGain);
    }

    [Fact]
    public void UnchangedSettings_AreNotWrittenAgain()
    {
        var s = Sample(1.2f);
        s.Save(File_);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(File_, stamp);

        Assert.True(s.Save(File_));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(File_));

        var loaded = AppSettings.Load(File_);
        Assert.True(loaded.Save(File_));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(File_));

        loaded.MicGain = 1.25f;
        loaded.Save(File_);
        Assert.NotEqual(stamp, File.GetLastWriteTimeUtc(File_));
    }

    [Fact]
    public void DeletedFile_IsWrittenAgain()
    {
        var s = Sample(1.2f);
        s.Save(File_);
        File.Delete(File_);
        s.Save(File_);
        Assert.Equal(1.2f, AppSettings.Load(File_).MicGain);
    }

    [Fact]
    public void DeletingTheFile_ResetsToDefaults()
    {
        // Deleting settings.json is the usual way to start over: the backup must not undo it.
        var s = Sample(1.2f);
        s.Save(File_);
        s.MicGain = 1.4f;
        s.Save(File_);
        File.Delete(File_);
        var fresh = AppSettings.Load(File_);
        Assert.Equal(1f, fresh.MicGain);
        Assert.Null(fresh.LoadProblem);
    }

    [Fact]
    public void BookkeepingIsNotSaved()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(File_, "{ broken");
        string json = JsonSerializer.Serialize(AppSettings.Load(File_));
        Assert.DoesNotContain("LoadProblem", json);
    }

    // ---- The output volume of 1.14 and before ----

    private AppSettings LoadOld(string json)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(File_, json);
        return AppSettings.Load(File_);
    }

    [Fact]
    public void OutputVolumeOf100Percent_ChangesNothing()
    {
        var s = LoadOld("""
            { "MicGain": 1.2, "MasterVolume": 1, "SoundboardVolume": 0.6, "GateThresholdDb": -40, "MonitorVoiceVolume": 0.4,
              "Profiles": [ { "Name": "A", "MicGain": 0.9, "MasterVolume": 1, "GateThresholdDb": -50 } ] }
            """);
        Assert.Equal((1.2f, 0.6f, -40f, 0.4f, 1f), (s.MicGain, s.SoundboardVolume, s.GateThresholdDb, s.MonitorVoiceVolume, s.MonitorSoundVolume));
        Assert.Equal((0.9f, -50f), (s.Profiles[0].MicGain, s.Profiles[0].GateThresholdDb));
        Assert.True(s.Save(File_));
        Assert.DoesNotContain("MasterVolume", File.ReadAllText(File_));
    }

    [Fact]
    public void OldOutputVolume_GoesIntoTheOtherVolumes_Once()
    {
        var s = LoadOld("""
            { "MicGain": 1.2, "MasterVolume": 0.5, "SoundboardVolume": 0.8, "GateThresholdDb": -40, "MonitorVoiceVolume": 0.5, "MonitorSoundVolume": 1,
              "Profiles": [ { "Name": "A", "MicGain": 0.8, "MasterVolume": 2, "GateThresholdDb": -50 }, { "Name": "Old" } ] }
            """);
        for (int start = 0; start < 3; start++)
        {
            Assert.Equal(0.6f, s.MicGain, 1e-5f);
            Assert.Equal(0.4f, s.SoundboardVolume, 1e-5f);
            Assert.Equal(-46.02f, s.GateThresholdDb, 0.01f); // the voice arrives there 6 dB quieter
            Assert.Equal(1f, s.MonitorVoiceVolume, 1e-5f);   // sounds as before in the headphones
            Assert.Equal(1.5f, s.MonitorSoundVolume, 1e-5f); // as far as the slider goes
            Assert.Equal(1.6f, s.Profiles[0].MicGain, 1e-5f);
            Assert.Equal(-43.98f, s.Profiles[0].GateThresholdDb, 0.01f);
            Assert.Equal((1f, -45f), (s.Profiles[1].MicGain, s.Profiles[1].GateThresholdDb));
            Assert.True(s.Save(File_));
            s = AppSettings.Load(File_);
        }
    }

    [Theory]
    [InlineData(2, 2, 2, 1)]     // four times as loud before
    [InlineData(0, 2, 0, 1)]     // mic off
    [InlineData(1.5, 0, 0, 0)]   // everything off
    public void OldOutputVolume_StaysWithinTheSliders(float gain, float master, float expectedGain, float expectedSoundboard)
    {
        var s = LoadOld($$"""{ "MicGain": {{gain}}, "MasterVolume": {{master}}, "SoundboardVolume": 0.8 }""");
        Assert.Equal((expectedGain, expectedSoundboard), (s.MicGain, s.SoundboardVolume));
        Assert.InRange(s.GateThresholdDb, -80, -20);
        Assert.InRange(s.MonitorVoiceVolume, 0, 1.5f);
        Assert.InRange(s.MonitorSoundVolume, 0, 1.5f);
    }
}
