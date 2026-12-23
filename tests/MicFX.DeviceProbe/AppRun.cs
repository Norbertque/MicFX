using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;
using MicFX.Audio;
using MicFX.Models;

namespace MicFX.DeviceProbe;

/// <summary>Runs MicFX.exe itself and reads its status line while the audio service goes away and comes back.</summary>
internal static class AppRun
{
    public static int Run(string exe, bool expectCrash)
    {
        int failures = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {what}");
            if (!ok) failures++;
        }

        Machine.StartAudio();
        var (mic, speaker) = (AudioDevices.GetCaptureDevices()[0], AudioDevices.GetRenderDevices()[0]);
        Directory.CreateDirectory(AppSettings.SettingsDir);
        File.WriteAllText(Path.Combine(AppSettings.SettingsDir, "settings.json"), JsonSerializer.Serialize(new AppSettings
        {
            InputDeviceId = mic.Id, InputDeviceName = mic.Name, OutputDeviceId = speaker.Id,
            MasterVolume = 0.1f, // the output comes back in through the cable: keep that from building up
            CableNoticeDismissed = true
        }));

        using var app = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })!;
        try
        {
            string last = "";
            bool WaitFor(Func<string, bool> wanted, int seconds)
            {
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < seconds && !app.HasExited)
                {
                    string status = Status(app.Id) ?? "(no window)";
                    if (status != last) Console.WriteLine($"[{DateTime.Now:HH:mm:ss.f}] status: {last = status}");
                    if (wanted(status)) return true;
                    Thread.Sleep(250);
                }
                return false;
            }
            bool Running(string s) => s.StartsWith("Running", StringComparison.Ordinal) && !s.Contains("sends no audio");

            Check(WaitFor(Running, 40), "MicFX is running");
            Thread.Sleep(2000);

            void Survives(string what, Action stop, Action start, int downFor)
            {
                if (app.HasExited) return;
                stop();
                WaitFor(_ => false, downFor);
                if (app.HasExited)
                {
                    Check(expectCrash, $"{what}: MicFX crashed (0x{app.ExitCode:X8})");
                    return;
                }
                Check(!Running(last), $"{what}: the status line says so");
                start();
                var clock = Stopwatch.StartNew();
                bool back = WaitFor(Running, 45);
                Check(back, $"{what}: MicFX is running again after {clock.Elapsed.TotalSeconds:0.0} s");
                WaitFor(_ => false, 7); // it has to stay that way
                Check(!back || Running(last), $"{what}: and stays so");
            }

            Survives("audio service stopped", () => Machine.StopAudio(), Machine.StartAudio, 8);
            Survives("audio service restarted at once", () => { Machine.StopAudio(); Machine.StartAudio(); }, () => { }, 2);
            Survives("both audio services stopped", () => Machine.StopAudio(endpointsToo: true), Machine.StartAudio, 8);
            Survives("device unplugged after that", Machine.Unplug, Machine.PlugIn, 5);
            Check(app.HasExited == expectCrash, app.HasExited ? "MicFX has crashed" : "MicFX is still open");
        }
        finally
        {
            if (!app.HasExited) app.Kill(); // started above
            Machine.StartAudio();
        }
        return failures;
    }

    private static string? Status(int processId)
    {
        try
        {
            var window = AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
            return window?.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "txtStatus"))?.Current.Name;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or System.Runtime.InteropServices.COMException)
        {
            return null; // the window is just closing
        }
    }
}
