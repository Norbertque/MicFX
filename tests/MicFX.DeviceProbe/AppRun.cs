using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;
using MicFX.Audio;
using MicFX.Models;

namespace MicFX.DeviceProbe;

/// <summary>Runs MicFX.exe itself and reads its status line while the audio service goes away and comes back.</summary>
internal static class AppRun
{
    public static int Run(string exe)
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

            bool started = WaitFor(Running, 40);
            Check(started, "MicFX is running");
            foreach (var cause in started ? Machine.Causes : Array.Empty<string>())
            {
                WaitFor(_ => false, 2);
                Console.WriteLine($"=== {cause}");
                Machine.Break(cause);
                WaitFor(_ => false, 6);
                if (cause.Contains("service") && !app.HasExited)
                    Check(last.Contains("audio service"), $"{cause}: the status line gives the reason");
                Machine.Repair(cause);
                var clock = Stopwatch.StartNew();
                bool back = WaitFor(Running, 45);
                double seconds = clock.Elapsed.TotalSeconds;
                WaitFor(_ => false, 5); // it has to stay that way
                if (app.HasExited)
                {
                    Check(false, $"{cause}: MicFX CRASHED (0x{app.ExitCode:X8})");
                    break;
                }
                Check(back && Running(last), $"{cause}: MicFX is running again, {seconds:0.0} s after the repair");
            }
        }
        finally
        {
            if (!app.HasExited) app.Kill(); // started above
            Machine.StartAudio();
        }
        return failures;
    }

    private static string? Status(int processId) => Read(processId, "txtStatus", e => e.Current.Name);

    /// <summary>Something about a control in the window, or null while there is no window or no such control.</summary>
    internal static T? Read<T>(int processId, string control, Func<AutomationElement, T> what)
    {
        try
        {
            var window = AutomationElement.RootElement.FindFirst(TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
            var element = window?.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, control));
            return element == null ? default : what(element);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or System.Runtime.InteropServices.COMException)
        {
            return default; // the window is just closing
        }
    }
}
