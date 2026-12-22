using MicFX.Audio;
using NAudio.Wave;
using Xunit;

namespace MicFX.Tests;

/// <summary>Input selection, loop guard, silence detection.</summary>
public class RoutingTests
{
    [Theory]
    [InlineData(false, new[] { "desk", "quest" }, "desk")]   // VD mic present but idle
    [InlineData(true, new[] { "desk", "quest" }, "quest")]   // carrying audio -> switch
    [InlineData(true, new[] { "desk" }, "desk")]             // unplugged
    [InlineData(false, new[] { "quest" }, "quest")]          // only idle preferred left
    [InlineData(true, new string[0], null)]
    public void ChooseInput_FollowsAudioActivity(bool preferredHasSound, string[] available, string? expected) =>
        Assert.Equal(expected, AudioDevices.ChooseInput("quest", "desk", available, preferredHasSound));

    [Fact]
    public void ChooseInput_WithoutPreferred_UsesPrimary() =>
        Assert.Equal("desk", AudioDevices.ChooseInput(null, "desk", new[] { "desk", "quest" }));

    private static readonly AudioDeviceInfo[] Speakers =
        { new("spk", "Speakers (Realtek)"), new("cable", "CABLE Input (VB-Audio Virtual Cable)") };

    [Fact]
    public void WithRemembered_KeepsSwitchedOffDevice()
    {
        var list = AudioDevices.WithRemembered(Speakers, "fiio", "FiiO (2- FiiO BTR17)");
        Assert.Equal(3, list.Count);
        Assert.Equal(new AudioDeviceInfo("fiio", "FiiO (2- FiiO BTR17) (not connected)"), list[2]);
    }

    [Fact]
    public void WithRemembered_LeavesConnectedDeviceAlone() =>
        Assert.Equal(Speakers, AudioDevices.WithRemembered(Speakers, "spk", "Speakers (Realtek)"));

    [Fact]
    public void WithRemembered_NothingRemembered() =>
        Assert.Equal(Speakers, AudioDevices.WithRemembered(Speakers, null, null));

    [Fact]
    public void WithRemembered_UnknownName() =>
        Assert.Equal("remembered device (not connected)",
            AudioDevices.WithRemembered(Speakers, "gone", null)[^1].Name);

    [Theory]
    [InlineData("CABLE Output (VB-Audio Virtual Cable)", "CABLE Input (VB-Audio Virtual Cable)", true)]
    [InlineData("CABLE-A Output (VB-Audio Cable A)", "CABLE-A Input (VB-Audio Cable A)", true)]
    [InlineData("Microphone (FIFINE K658 Microphone)", "CABLE Input (VB-Audio Virtual Cable)", false)]
    [InlineData("Microphone (Virtual Desktop Audio)", "CABLE Input (VB-Audio Virtual Cable)", false)]
    [InlineData("Microphone (Logi Webcam C920e)", "Speakers (Logi Webcam C920e)", false)]
    public void VirtualCableLoop_IsDetected(string input, string output, bool loop) =>
        Assert.Equal(loop, AudioDevices.IsVirtualCableLoop(input, output));

    [Fact]
    public void DigitalSilence_DistinguishesIdleFromNoiseFloor()
    {
        var silent = new byte[960];
        var floor = new byte[960];
        floor[517] = 1;
        Assert.True(MicActivityProbe.IsDigitalSilence(silent, silent.Length));
        Assert.False(MicActivityProbe.IsDigitalSilence(floor, floor.Length));
    }

    /// <summary>
    /// The real-time priority wrapper must pass audio through untouched, and
    /// must not fail where avrt.dll does not exist (this test run).
    /// </summary>
    [Fact]
    public void RealtimeThreadWrapper_PassesAudioThrough()
    {
        var x = new float[4800];
        for (int i = 0; i < x.Length; i++) x[i] = MathF.Sin(i * 0.01f);
        var y = TestSignals.ReadAll(new RealtimeThreadSampleProvider(TestSignals.FromArray(x)), x.Length);
        Assert.Equal(x, y);
    }
}
