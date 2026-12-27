using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MicFX.Audio;
using MicFX.Models;

namespace MicFX;

public partial class MainWindow
{
    private static readonly AudioDeviceInfo NoDevice = new("", "(none)");

    // Switch to the preferred mic as soon as it carries audio, but wait a while
    // before handing back, so a pause in speech is not mistaken for a
    // disconnect.
    private static readonly TimeSpan PreferredSoundWindow = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan SwitchBackAfterSilence = TimeSpan.FromSeconds(8);

    private DeviceWatcher? deviceWatcher;
    private DispatcherTimer? deviceDebounce;
    private DispatcherTimer? autoSwitchTimer;
    private readonly MicActivityProbe probe = new();
    private string? activeInputId;
    private string runningStatus = "";
    private string runningDevices = "";

    // Active capture devices for the once-a-second auto-switch check. Rebuilt
    // by PopulateDevices; any device notification marks it stale at once (the
    // full refresh is debounced), so a decision never uses an outdated list.
    private List<AudioDeviceInfo> captureDevicesCache = new();
    private bool captureDevicesStale = true;

    // What the pickers were last filled with, and whether that failed.
    private List<AudioDeviceInfo> shownCaptureDevices = new();
    private List<AudioDeviceInfo> shownRenderDevices = new();
    private bool devicesUnread;

    // The user wants the engine running, but the chosen mic or output is
    // missing (unplugged, not up yet after boot) or cannot be opened: it starts
    // as soon as the device is back.
    private bool waitingForMic;
    private string waitingStatus = "";

    // While waiting: when to try again. Soon for a device that is there but
    // cannot be opened. For a missing one OnDevicesChanged is what counts, and
    // this only makes sure that a lost notification cannot leave MicFX stopped.
    private DateTime? retryMicAt;
    private static readonly TimeSpan LookAgainAfter = TimeSpan.FromSeconds(30);

    // Why the last StartEngine failed; null when it did not, or when trying
    // again cannot help (a mic with a format MicFX does not support).
    private string? startError;

    // Mic recovery: a stream that ends with an error is reported by the engine
    // (OnCaptureFailed), one that just goes quiet is noticed by the watchdog.
    private readonly CaptureWatchdog captureWatchdog = new();
    private string? watchedInputId;
    private DateTime lastCaptureRestart;
    private string silentMicStatus = "";
    private int lostChecks; // how many times in a row CheckCapture found a stream that has ended
    private static readonly TimeSpan RestartGuard = TimeSpan.FromSeconds(5);

    // Monitor recovery: a failed or missing headphone device is retried by
    // EnsureMonitor, but not more often than this allows.
    private DateTime nextMonitorAttempt;
    private static readonly TimeSpan MonitorRetryAfterReset = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MonitorRetryAfterError = TimeSpan.FromSeconds(5);
    private DateTime lastOutputRestart;

    // ---------- devices ----------

    /// <summary>
    /// Reads the devices and refills the lists, or leaves them alone when
    /// <paramref name="onlyIfChanged"/> is set and they are up to date. Windows
    /// can refuse to list its devices while one of them vanishes. Then the lists
    /// stay as they are and the one-second timer tries again.
    /// </summary>
    private void PopulateDevices(bool onlyIfChanged = false)
    {
        var selectedMic = (comboMic.SelectedItem as AudioDeviceInfo)?.Id ?? settings.InputDeviceId;
        var selectedPreferred = (comboMicPreferred.SelectedItem as AudioDeviceInfo)?.Id
                                ?? settings.PreferredInputDeviceId;
        var selectedOut = (comboOutput.SelectedItem as AudioDeviceInfo)?.Id ?? settings.OutputDeviceId;
        var selectedMon = (comboMonitor.SelectedItem as AudioDeviceInfo)?.Id ?? settings.MonitorDeviceId;

        // Everything that can fail comes first: a half-filled list would lose the choice in the others.
        List<AudioDeviceInfo> captureDevices, renderDevices;
        try
        {
            captureDevices = AudioDevices.GetCaptureDevices();
            renderDevices = AudioDevices.GetRenderDevices();
            selectedMic ??= AudioDevices.GetDefaultCaptureDeviceId(); // first run: nothing remembered yet
            selectedMon ??= AudioDevices.GetDefaultRenderDeviceId();
        }
        catch
        {
            devicesUnread = true;
            return;
        }
        devicesUnread = false;
        captureDevicesCache = captureDevices;
        captureDevicesStale = false;
        if (onlyIfChanged && captureDevices.SequenceEqual(shownCaptureDevices) && renderDevices.SequenceEqual(shownRenderDevices))
            return;
        shownCaptureDevices = captureDevices;
        shownRenderDevices = renderDevices;

        bool wasInitializing = initializing;
        initializing = true;
        try
        {
            // The device lists keep a remembered device even while it is unplugged
            // or switched off ("(not connected)"), so the choice survives until it
            // is back instead of falling to whatever Windows uses by default.
            comboMic.ItemsSource = AudioDevices.WithRemembered(captureDevices, selectedMic, settings.InputDeviceName);
            comboMicPreferred.ItemsSource = AudioDevices.WithRemembered(
                captureDevices.Prepend(NoDevice), selectedPreferred, settings.PreferredInputDeviceName);
            comboOutput.ItemsSource = renderDevices;
            comboMonitor.ItemsSource = AudioDevices.WithRemembered(
                renderDevices, selectedMon, settings.MonitorDeviceName);
            // Learn the names while the devices are visible, for the placeholder later.
            if (captureDevices.FirstOrDefault(d => d.Id == selectedMic) is { } micDevice)
                settings.InputDeviceName = micDevice.Name;
            if (renderDevices.FirstOrDefault(d => d.Id == selectedMon) is { } monitorDevice)
                settings.MonitorDeviceName = monitorDevice.Name;

            SelectById(comboMic, selectedMic);
            SelectById(comboOutput, selectedOut);
            SelectById(comboMonitor, selectedMon);
            SelectById(comboMicPreferred, selectedPreferred);
            if (comboMicPreferred.SelectedItem == null)
                comboMicPreferred.SelectedItem = NoDevice;
        }
        finally
        {
            initializing = wasInitializing;
        }
    }

    private static void SelectById(ComboBox combo, string? id)
    {
        if (id == null) return;
        foreach (AudioDeviceInfo item in combo.Items)
        {
            if (item.Id == id)
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    // ---------- engine control ----------

    private void TryAutoStart()
    {
        // A remembered device that is not there yet is waited for.
        if ((comboMic.SelectedItem != null || settings.InputDeviceId != null)
            && (comboOutput.SelectedItem != null || settings.OutputDeviceId != null))
            StartUnattended();
    }

    /// <summary>
    /// Starts or restarts the engine when nobody has just asked for it: at
    /// launch, when the mic is switched, comes back or has failed. MicFX may be
    /// in the tray then, where an error message helps nobody, so a mic that
    /// cannot be opened (another app has it, the device is still resetting) is
    /// tried again until it can be, or until the user presses Stop.
    /// </summary>
    private void StartUnattended()
    {
        StartEngine();
        if (startError != null) RetryLater(startError);
    }

    private void RetryLater(string reason)
    {
        var delay = captureWatchdog.NextRetryDelay();
        WaitForMic($"Not running, next try in {delay.TotalSeconds:0} s: {reason}");
        SetStatusDot("error");
        retryMicAt = DateTime.UtcNow + delay;
    }

    /// <summary>
    /// The mic to actually run with: the auto-switch device while it is
    /// carrying audio, otherwise the primary one.
    /// </summary>
    private AudioDeviceInfo? ResolveInputDevice()
    {
        if (captureDevicesStale)
        {
            try
            {
                captureDevicesCache = AudioDevices.GetCaptureDevices();
                captureDevicesStale = false;
            }
            catch
            {
                // A device is just vanishing: the last list has to do, and it is read again next time.
            }
        }
        var available = captureDevicesCache;
        var ids = available.Select(d => d.Id).ToHashSet();
        string? primary = (comboMic.SelectedItem as AudioDeviceInfo)?.Id;
        string? preferred = PreferredInputId();
        string? chosen = AudioDevices.ChooseInput(preferred, primary, ids, PreferredHasSound(preferred));
        return chosen == null ? null : available.First(d => d.Id == chosen);
    }

    private string? PreferredInputId()
    {
        string? id = (comboMicPreferred.SelectedItem as AudioDeviceInfo)?.Id;
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>
    /// Whether the preferred mic is currently carrying audio. While it is the
    /// active input the engine's own stream answers that; otherwise the probe
    /// listening to it does.
    /// </summary>
    private bool PreferredHasSound(string? preferredId)
    {
        if (preferredId == null) return false;
        if (engine.IsRunning && activeInputId == preferredId)
            return engine.SinceInputSound < SwitchBackAfterSilence;
        return probe.DeviceId == preferredId && probe.HasSoundWithin(PreferredSoundWindow);
    }

    /// <summary>
    /// Keeps a probe on the preferred mic whenever it is not the one in use, so
    /// its activity can be seen without routing it anywhere.
    /// </summary>
    private void UpdateProbe()
    {
        string? preferred = PreferredInputId();
        if (preferred == null || (engine.IsRunning && activeInputId == preferred))
        {
            probe.Stop();
            return;
        }
        if (probe.IsWatching(preferred) || probe.RecentlyFailed(preferred)) return;
        try
        {
            probe.Watch(AudioDevices.GetDevice(preferred));
        }
        catch
        {
            probe.Stop(); // device vanished between enumeration and opening
        }
    }

    private void EvaluateAutoSwitch()
    {
        if (!engine.IsRunning || PreferredInputId() == null) return;
        var chosen = ResolveInputDevice();
        if (chosen != null && chosen.Id != activeInputId)
            StartUnattended();
        else
            UpdateProbe();
    }

    private void StartEngine()
    {
        startError = null;
        retryMicAt = null;
        if (comboOutput.SelectedItem is not AudioDeviceInfo render)
        {
            if (settings.OutputDeviceId != null)
                WaitForMic("Waiting for the output device: MicFX starts when it's connected.");
            else
                txtStatus.Text = "Select an output device first.";
            return;
        }
        if (ResolveInputDevice() is not AudioDeviceInfo mic)
        {
            if (comboMic.SelectedItem is AudioDeviceInfo wanted)
                WaitForMic($"Waiting for {DeviceName(wanted)}: MicFX starts when it's connected.");
            else
                txtStatus.Text = "Select a microphone first.";
            return;
        }

        if (AudioDevices.IsVirtualCableLoop(mic.Name, render.Name))
        {
            StopEngine();
            txtStatus.Text = $"\"{mic.Name}\" is the other end of \"{render.Name}\" — " +
                             "capturing it would feed the output back into itself. Pick a real microphone.";
            return;
        }

        if (mic.Id != watchedInputId)
        {
            watchedInputId = mic.Id;
            captureWatchdog.Reset();
        }
        // Exclusive access is refused while anyone else has the mic open, the probe included.
        if (CurrentLatencyMode() == "Lowest" && probe.IsWatching(mic.Id)) probe.Stop();

        try
        {
            ShowSettingsOf(mic);
            engine.Start(AudioDevices.GetDevice(mic.Id), AudioDevices.GetDevice(render.Id));
            waitingForMic = false;
            activeInputId = mic.Id;
            UpdateProbe();
            ApplyMonitor();
            btnStartStop.Content = "Stop";
            SetStatusDot("running");
            runningDevices = $"{mic.Name}  →  {render.Name}";
            runningStatus = BuildRunningStatus();
            txtStatus.Text = runningStatus;
        }
        catch (Exception ex)
        {
            engine.Stop();
            startError = ex is NotSupportedException ? null : AudioDevices.Describe(ex);
            waitingForMic = false;
            activeInputId = null;
            btnStartStop.Content = "Start";
            SetStatusDot("error");
            txtStatus.Text = "Error: " + AudioDevices.Describe(ex);
        }
    }

    /// <summary>
    /// Each mic has its own settings. When the other one is about to run, the one running now
    /// stops first, so that it is never heard with settings that are not its own.
    /// </summary>
    private void ShowSettingsOf(AudioDeviceInfo mic)
    {
        var choice = mic.Id == PreferredInputId() && mic.Id != (comboMic.SelectedItem as AudioDeviceInfo)?.Id
            ? MicChoice.AutoSwitch
            : MicChoice.Main;
        if (choice == Mics.Live) return;
        engine.Stop();
        Mics.SwitchTo(choice);
        RefreshProfiles();
    }

    private string BuildRunningStatus()
    {
        string status = $"Running — {runningDevices}  (~{engine.EstimatedLatencyMs} ms)";
        if (engine.CaptureNote != null) status += $"  ({engine.CaptureNote})";
        if (engine.MicQualityNote != null) status += $"  ({engine.MicQualityNote})";
        return status;
    }

    /// <summary>Updates the delay shown in the status line, e.g. after the AI voice was switched.</summary>
    private void RefreshRunningStatus()
    {
        if (!engine.IsRunning || runningDevices.Length == 0) return;
        bool showing = txtStatus.Text == runningStatus;
        runningStatus = BuildRunningStatus();
        if (showing) txtStatus.Text = runningStatus;
    }

    /// <summary>
    /// Stops the graph but keeps the intent to run: OnDevicesChanged starts it
    /// again when the mic is back, and the Stop button cancels the wait.
    /// </summary>
    private void WaitForMic(string status)
    {
        engine.Stop();
        if (AudioService.IsStopped) status = "The Windows audio service is not running: MicFX continues when it's back.";
        // Still waiting for the same thing: leave the status line to what was written there since.
        if (!waitingForMic || status != waitingStatus) txtStatus.Text = status;
        waitingForMic = true;
        waitingStatus = status;
        retryMicAt = DateTime.UtcNow + LookAgainAfter;
        activeInputId = null;
        UpdateProbe();
        btnStartStop.Content = "Stop";
        SetStatusDot("idle");
        meterIn.Value = 0;
        meterOut.Value = 0;
    }

    /// <summary>Colours the header dot: running, stopped or failed. The dot at the mic follows.</summary>
    private void SetStatusDot(string state)
    {
        statusDot.Fill = (Brush)FindResource(state switch
        {
            "running" => "MeterBrush",
            "error" => "ErrorBrush",
            _ => "IdleBrush"
        });
        RefreshProfiles();
    }

    /// <summary>
    /// Watches for devices appearing and disappearing so the preferred mic can
    /// take over (and hand back) without touching anything downstream.
    /// Notifications arrive on a COM thread and can burst, so they are
    /// marshalled to the UI thread and debounced.
    /// </summary>
    private void StartDeviceWatcher()
    {
        deviceDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        deviceDebounce.Tick += (_, _) =>
        {
            deviceDebounce!.Stop();
            OnDevicesChanged();
        };

        deviceWatcher = new DeviceWatcher();
        deviceWatcher.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            captureDevicesStale = true;
            deviceDebounce!.Stop();
            deviceDebounce.Start();
        });

        // Presence changes alone cannot tell whether a virtual mic is live, so
        // poll its activity as well.
        autoSwitchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        autoSwitchTimer.Tick += (_, _) =>
        {
            Guarded(() => { if (devicesUnread) OnDevicesChanged(); });
            Guarded(CheckCapture);
            Guarded(EvaluateAutoSwitch);
            Guarded(EnsureMonitor);
            Guarded(RefreshRunningStatus); // the mic's buffer grows when it has gaps
        };
        autoSwitchTimer.Start();
        UpdateProbe();
    }

    /// <summary>
    /// For the steps of the one-second timer: WPF never fires a timer again
    /// whose handler has thrown, and every recovery depends on this one.
    /// </summary>
    private static void Guarded(Action step)
    {
        try { step(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private void OnDevicesChanged()
    {
        PopulateDevices();
        if (devicesUnread) return; // comes back here in a second
        if (!engine.IsRunning)
        {
            if (waitingForMic && ResolveInputDevice() != null) StartUnattended();
            return;
        }

        var chosen = ResolveInputDevice();
        if (chosen == null)
        {
            if (comboMic.SelectedItem is AudioDeviceInfo mic)
            {
                WaitForMic($"{DeviceName(mic)} disconnected: MicFX resumes when it's back.");
                return;
            }
            StopEngine();
            txtStatus.Text = "Microphone disconnected.";
            return;
        }
        if (captureWatchdog.GaveUp) captureWatchdog.Reset(); // something changed: worth another try
        else if (chosen.Id == activeInputId && !engine.CaptureLost && !engine.OutputLost)
        {
            EnsureMonitor(); // e.g. the headphones were just switched on
            return;
        }
        StartUnattended(); // on the newly preferred/available mic, or the same one once more
    }

    private void StopEngine()
    {
        engine.Stop();
        waitingForMic = false;
        retryMicAt = null;
        btnStartStop.Content = "Start";
        SetStatusDot("idle");
        txtStatus.Text = "Stopped";
        meterIn.Value = 0;
        meterOut.Value = 0;
    }

    private void RestartIfRunning()
    {
        if (!engine.IsRunning && !waitingForMic) return;
        captureWatchdog.Reset();
        if (waitingForMic || engine.CaptureLost || engine.OutputLost) StartUnattended(); // must not end the recovery
        else StartEngine();
    }

    private void ApplyMonitor()
    {
        if (!engine.IsRunning) return;
        var info = comboMonitor.SelectedItem as AudioDeviceInfo;
        if (chkMonitor.IsChecked != true || info == null || !AudioDevices.IsActiveRender(info.Id))
        {
            // Off, or the headphones aren't connected right now (the list shows
            // them as "not connected"); EnsureMonitor opens them once they are.
            engine.SetMonitor(null, false);
            return;
        }
        try
        {
            engine.SetMonitor(AudioDevices.GetDevice(info.Id), true);
            if (txtStatus.Text.StartsWith("Monitor error", StringComparison.Ordinal))
                txtStatus.Text = runningStatus;
        }
        catch (Exception ex)
        {
            nextMonitorAttempt = DateTime.UtcNow + MonitorRetryAfterError;
            txtStatus.Text = "Monitor error: " + AudioDevices.Describe(ex);
        }
    }

    /// <summary>
    /// Opens the monitor when it should be playing but isn't: the headphones
    /// were switched on after MicFX started, or their stream died (power
    /// cycle, format change). Runs every second, so it does nothing — not even
    /// a device lookup — while the monitor is playing on the selected device.
    /// </summary>
    private void EnsureMonitor()
    {
        if (!engine.IsRunning || chkMonitor.IsChecked != true) return;
        if (comboMonitor.SelectedItem is not AudioDeviceInfo info) return;
        if (engine.MonitorPlaying && engine.MonitorDeviceId == info.Id) return;
        if (DateTime.UtcNow < nextMonitorAttempt || !AudioDevices.IsActiveRender(info.Id)) return;
        ApplyMonitor();
    }

    private void OnMonitorFailed()
    {
        // A device that reset (format change, power blip) is usually back
        // within a moment; one that was switched off returns via the watcher.
        nextMonitorAttempt = DateTime.UtcNow + MonitorRetryAfterReset;
    }

    /// <summary>
    /// The virtual cable stream died (e.g. its format was changed). Restart
    /// the engine to reopen it; if that fails right away again, keep trying
    /// with pauses in between.
    /// </summary>
    private void OnOutputFailed(Exception ex)
    {
        if (!engine.IsRunning || !engine.OutputLost) return; // already restarted for another reason
        if (DateTime.UtcNow - lastOutputRestart < RestartGuard)
        {
            RetryLater("the output device keeps failing. " + AudioDevices.Describe(ex));
            return;
        }
        lastOutputRestart = DateTime.UtcNow;
        StartUnattended();
    }

    /// <summary>
    /// The mic's stream ended with an error. Its device may be gone, which is
    /// for OnDevicesChanged to handle: the notification that leads there is
    /// debounced and comes later than this. Otherwise it was reset (a format
    /// change, a quick replug) or taken over by another app: open it again at
    /// once, but not over and over.
    /// </summary>
    private void OnCaptureFailed(Exception ex)
    {
        if (!engine.IsRunning || !engine.CaptureLost) return; // already restarted for another reason
        captureDevicesStale = true;
        if (ResolveInputDevice()?.Id != activeInputId)
        {
            OnDevicesChanged();
            return;
        }

        if (engine.CaptureFlow is { Exclusive: true } flow && flow.Running < RestartGuard)
        {
            engine.DisableExclusiveCapture(); // and try shared mode right away; happens once per mic
        }
        else if (DateTime.UtcNow - lastCaptureRestart < RestartGuard)
        {
            RetryLater(AudioDevices.Describe(ex));
            return;
        }
        lastCaptureRestart = DateTime.UtcNow;
        StartUnattended();
    }

    /// <summary>
    /// Once a second: tries a mic again that could not be opened, and restarts
    /// one whose stream is open but has gone quiet.
    /// </summary>
    private void CheckCapture()
    {
        if (waitingForMic && DateTime.UtcNow >= retryMicAt)
        {
            PopulateDevices(onlyIfChanged: true);
            StartUnattended();
            return;
        }
        if (engine.CaptureLost || engine.OutputLost)
        {
            // OnCaptureFailed or OnOutputFailed is on its way, or it is waiting
            // for the device lists. If nothing comes of it, start here.
            if (++lostChecks < 3) return;
            lostChecks = 0;
            StartUnattended();
            return;
        }
        lostChecks = 0;
        if (engine.CaptureFlow is not { } flow) return;
        switch (captureWatchdog.Check(flow))
        {
            case CaptureVerdict.Restart:
                StartUnattended();
                break;
            case CaptureVerdict.RestartShared:
                engine.DisableExclusiveCapture();
                StartUnattended();
                break;
            case CaptureVerdict.GiveUp:
                string name = captureDevicesCache.FirstOrDefault(d => d.Id == activeInputId)?.Name ?? "the microphone";
                silentMicStatus = $"Running, but {name} sends no audio data. Check it, or choose another microphone.";
                txtStatus.Text = silentMicStatus;
                break;
            case CaptureVerdict.Fine:
                if (!captureWatchdog.GaveUp && txtStatus.Text == silentMicStatus) txtStatus.Text = runningStatus;
                break;
        }
    }

    /// <summary>Selects the virtual cable as output if none is chosen yet, or tells the user that there is none.</summary>
    private void CheckCableSetup()
    {
        var cable = comboOutput.Items.Cast<AudioDeviceInfo>()
            .FirstOrDefault(d => d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));

        if (cable != null)
        {
            if (comboOutput.SelectedItem == null) SelectById(comboOutput, cable.Id);
            return;
        }

        if (settings.CableNoticeDismissed) return;

        ShowNotice(
            "No virtual cable found. MicFX needs one so Discord/OBS can use the processed mic — " +
            "install the free VB-Audio Cable (run as admin, then reboot).",
            "Get VB-Cable", () => OpenUrl("https://vb-audio.com/Cable/"),
            "Re-check", () =>
            {
                PopulateDevices();
                var found = comboOutput.Items.Cast<AudioDeviceInfo>()
                    .FirstOrDefault(d => d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
                if (found != null)
                {
                    SelectById(comboOutput, found.Id);
                    HideNotice();
                    txtStatus.Text = "Virtual cable found and selected as output.";
                    TryAutoStart();
                }
            },
            onClose: () => settings.CableNoticeDismissed = true);
    }

    // ---------- device and monitor controls ----------

    private void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (engine.IsRunning || waitingForMic)
        {
            StopEngine();
            return;
        }
        captureWatchdog.Reset();
        engine.AllowExclusiveCapture();
        StartEngine();
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e) => PopulateDevices();

    private void Device_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing) return;
        if (PreferredInputId() != null) Mics.AddAutoSwitchMic();
        RestartIfRunning();
        // Not running, and there is no second mic any more to show the settings of.
        if (PreferredInputId() == null) Mics.SwitchTo(MicChoice.Main);
        RefreshProfiles();
    }

    private void Monitor_Changed(object sender, RoutedEventArgs e)
    {
        if (initializing) return;
        ApplyMonitor();
    }

    private void MonitorVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (lblMonitorVoice != null) lblMonitorVoice.Text = $"{sliderMonitorVoice.Value * 100:0}%";
        if (lblMonitorSound != null) lblMonitorSound.Text = $"{sliderMonitorSound.Value * 100:0}%";
        if (initializing) return;
        engine.SetMonitorVolumes((float)sliderMonitorVoice.Value, (float)sliderMonitorSound.Value);
    }
}
