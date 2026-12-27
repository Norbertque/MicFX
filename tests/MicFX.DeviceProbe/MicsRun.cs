using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using MicFX.Audio;
using MicFX.Models;

namespace MicFX.DeviceProbe;

/// <summary>
/// Runs MicFX.exe with the settings file of 1.14.2 and works its window: each of the two mics
/// has to keep its own settings. There is only one real mic here. It is picked for "Auto-switch
/// to" and the other box holds one that is not connected, so MicFX runs the second mic; picking
/// the real one in the first box as well makes it the main mic.
/// </summary>
internal static class MicsRun
{
    private const string Away = "Desk mic (not connected)";

    public static int Run(string exe, string pictures)
    {
        int failures = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {what}");
            if (!ok) failures++;
        }

        Machine.StartAudio();
        Directory.CreateDirectory(pictures);
        var (mic, speaker) = (AudioDevices.GetCaptureDevices()[0], AudioDevices.GetRenderDevices()[0]);
        string file = Path.Combine(AppSettings.SettingsDir, "settings.json");
        Directory.CreateDirectory(AppSettings.SettingsDir);
        // Quiet: the output comes back in through the cable, which must not build up.
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            InputDeviceId = "{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}", InputDeviceName = "Desk mic",
            PreferredInputDeviceId = mic.Id, PreferredInputDeviceName = mic.Name,
            OutputDeviceId = speaker.Id, CableNoticeDismissed = true,
            MicGain = 0.4, MasterVolume = 0.5, SoundboardVolume = 0.8, GateEnabled = false, GateThresholdDb = -45,
            ActiveProfile = "Desk",
            Profiles = new object[]
            {
                new { Name = "Desk", MicGain = 0.4, MasterVolume = 0.5, GateThresholdDb = -45, EqGainsDb = new float[10] },
                new { Name = "VR", MicGain = 0.1, MasterVolume = 1.5, GateEnabled = true, GateThresholdDb = -60, CompressorEnabled = true, CompressorAmount = 80, EqGainsDb = new float[] { 0, 0, 0, 0, 0, 0, 3, 3, 0, 0 } },
            },
        }));

        Process? app = null;
        try
        {
            app = Start();
            Window(app).SetSize(1140, 860);
            Expect("after the update, the second mic runs with the old settings", 20, gate: false, header: "Desk", main: "Desk", second: "Desk");
            Check(Get("sliderSoundVol") is { } sound && Math.Abs(sound - 0.4) < 0.001, $"the old output volume went into the soundboard: {Get("sliderSoundVol"):0.00}");
            Check(Get("sliderMaster") == null, "there is one volume for the voice");
            Picture("1-after-the-update");

            Pick("comboMicPreferredProfile", "VR");
            Expect("the running mic gets another profile", 15, gate: true, header: "VR", main: "Desk", second: "VR");
            Set("sliderMicGain", 0.12);

            Pick("comboMic", mic.Name);
            Expect("the main mic takes over", 20, gate: false, header: "Desk", main: "Desk", second: "VR");
            Check(Status().StartsWith("Running", StringComparison.Ordinal), Status());
            Picture("2-main-mic");

            Pick("comboMicProfile", "No profile");
            Set("sliderMicGain", 0.22);
            Pick("comboMic", Away);
            Expect("back to the second mic", 12, gate: true, header: "VR", main: "No profile", second: "VR");
            Picture("3-second-mic");

            Pick("comboMicPreferredProfile", "Desk");
            Pick("comboMicProfile", "VR"); // for the mic that is not running
            Expect("a profile for the other mic changes nothing here", 20, gate: false, header: "Desk", main: "VR", second: "Desk");
            Set("sliderMicGain", 0.18);

            Thread.Sleep(4000); // it saves two seconds after the last change
            app.Kill(); // as in a crash
            app.WaitForExit();
            string saved = File.ReadAllText(file);
            Check(!saved.Contains("MasterVolume"), "the file holds no output volume any more");

            app = Start();
            Expect("after a restart, the second mic still has its own", 18, gate: false, header: "Desk", main: "VR", second: "Desk");
            Pick("comboMic", mic.Name);
            Expect("and the main mic its own", 15, gate: true, header: "VR", main: "VR", second: "Desk");

            Pick("comboMicPreferred", "(none)");
            Thread.Sleep(1000);
            Check(AppRun.Read(app.Id, "comboMicProfile", e => (bool?)e.Current.IsOffscreen) is null or true, "with one mic the boxes are gone");
            Expect("with one mic", 15, gate: true, header: "VR", main: null, second: null);
            Picture("4-one-mic");
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
            if (app is { HasExited: false }) Picture("failed");
        }
        finally
        {
            if (app is { HasExited: false }) app.Kill(); // started above
        }
        return failures;

        Process Start()
        {
            var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })!;
            var clock = Stopwatch.StartNew();
            while (AppRun.Read(process.Id, "txtStatus", e => e.Current.Name)?.StartsWith("Running", StringComparison.Ordinal) != true)
            {
                if (clock.Elapsed.TotalSeconds > 40) throw new TimeoutException("MicFX does not run");
                Thread.Sleep(250);
            }
            Thread.Sleep(1000);
            return process;
        }

        string Status() => AppRun.Read(app!.Id, "txtStatus", e => e.Current.Name) ?? "";

        double? Get(string slider) =>
            AppRun.Read(app!.Id, slider, e => (double?)((RangeValuePattern)e.GetCurrentPattern(RangeValuePattern.Pattern)).Current.Value);

        void Set(string slider, double value)
        {
            AppRun.Read(app!.Id, slider, e => { ((RangeValuePattern)e.GetCurrentPattern(RangeValuePattern.Pattern)).SetValue(value); return true; });
            Thread.Sleep(300);
        }

        string? Selected(string box) => AppRun.Read(app!.Id, box, e =>
            ((SelectionPattern)e.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection().FirstOrDefault()?.Current.Name ?? "");

        void Pick(string box, string item)
        {
            bool? picked = AppRun.Read(app!.Id, box, e =>
            {
                var list = (ExpandCollapsePattern)e.GetCurrentPattern(ExpandCollapsePattern.Pattern);
                list.Expand();
                Thread.Sleep(300);
                var choice = e.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, item));
                if (choice != null) ((SelectionItemPattern)choice.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                list.Collapse();
                return (bool?)(choice != null);
            });
            if (picked != true) throw new InvalidOperationException($"no \"{item}\" in {box}");
            Thread.Sleep(1000);
        }

        void Expect(string when, double percent, bool gate, string header, string? main, string? second)
        {
            double volume = 100 * (Get("sliderMicGain") ?? double.NaN);
            bool? gateOn = AppRun.Read(app!.Id, "chkGate", e =>
                (bool?)(((TogglePattern)e.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On));
            string? inHeader = Selected("comboProfile"), forMain = Selected("comboMicProfile"), forSecond = Selected("comboMicPreferredProfile");
            Check(Math.Abs(volume - percent) < 0.1 && gateOn == gate && inHeader == header
                  && (main == null || forMain == main) && (second == null || forSecond == second),
                $"{when}: mic volume {volume:0.0}%, gate {gateOn}, profiles: header \"{inHeader}\", main \"{forMain}\", second \"{forSecond}\"");
        }

        void Picture(string name) => Window(app!).Save(Path.Combine(pictures, name + ".png"));
    }

    private static MainWindowOf Window(Process app)
    {
        app.Refresh();
        return new MainWindowOf(app.MainWindowHandle);
    }

    private readonly record struct MainWindowOf(IntPtr Handle)
    {
        public void SetSize(int width, int height)
        {
            MoveWindow(Handle, 0, 0, width, height, true);
            Thread.Sleep(500);
        }

        public void Save(string path)
        {
            GetWindowRect(Handle, out var r);
            using var bitmap = new Bitmap(r.Right - r.Left, r.Bottom - r.Top);
            using (var g = Graphics.FromImage(bitmap))
            {
                var dc = g.GetHdc();
                PrintWindow(Handle, dc, 2); // 2: what the window really shows, also where it leaves the screen
                g.ReleaseHdc(dc);
            }
            bitmap.Save(path, ImageFormat.Png);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
}
