using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MicFX.AiVoice;
using MicFX.Audio;
using MicFX.Models;
using Microsoft.Win32;

namespace MicFX;

/// <summary>
/// The VOICE card: the AI voice, its downloads, model and status. What loads when,
/// and what is heard meanwhile, is decided by <see cref="AiVoiceController"/>.
/// </summary>
public partial class MainWindow : IAiVoiceWindow
{
    private static readonly TimeSpan AiUnloadAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AiWarningHold = TimeSpan.FromSeconds(4);

    private AiVoiceController? aiController;
    private AiVoiceHost? aiHost;
    private DispatcherTimer? aiStatusTimer;
    private DispatcherTimer? aiUnloadTimer;
    private bool aiUiUpdating;
    private bool aiDropoutNotified;
    private VoiceStream? aiSeenStream;
    private long aiSeenMisses;
    private DateTime aiWarningUntil;
    private string aiNotified = ""; // the AI voice problem last put in the status line

    private AiVoiceController AiController => aiController ??= new AiVoiceController(settings, this, () => AiHost);

    private AiVoiceHost AiHost => aiHost ??= new AiVoiceHost(new AiVoiceHostOptions { Root = Path.Combine(AppSettings.SettingsDir, "ai") });

    /// <summary>Whether the user can see the window, so a dialog or a line in it reaches them.</summary>
    private bool AiWindowSeen => IsVisible && WindowState != WindowState.Minimized;

    void IAiVoiceWindow.Play(bool on, VoiceStream? stream) => engine.SetAiVoice(on, stream);
    bool IAiVoiceWindow.ChooseModel() => ChooseVoiceModel();
    AiDownloadAnswer IAiVoiceWindow.ConfirmDownloads(IReadOnlyList<FileSet> missing) => ConfirmAiDownloads(missing);
    void IAiVoiceWindow.Notify(string problem) => NotifyAiProblem(problem);
    void IAiVoiceWindow.Refresh() => UpdateAiVoiceUi();
    void IAiVoiceWindow.Post(Action action) => Dispatcher.BeginInvoke(action);

    /// <summary>
    /// Shows the saved settings and hands the switch to the engine. Runs before the engine
    /// starts, so with the AI voice on it starts silent instead of with the real voice.
    /// </summary>
    private void ApplyAiVoiceSettingsToUi()
    {
        aiUiUpdating = true;
        SelectByTag(comboAiBackend, settings.AiVoiceBackend);
        SelectByTag(comboAiDelay, settings.AiVoiceDelay);
        SelectByTag(comboAiQuality, settings.AiVoiceQuality);
        sliderAiVoiceIndex.Value = settings.AiVoiceIndexRate;
        sliderAiVoicePitch.Value = settings.AiVoicePitch;
        lblAiVoicePitch.Text = PitchLabel(settings.AiVoicePitch);
        aiUiUpdating = false;
        AiController.BeforeEngineStart();
        UpdateAiVoiceUi();
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if ((string)item.Tag == tag)
            {
                item.IsSelected = true;
                return;
            }
        }
    }

    private static string PitchLabel(double semitones) => semitones switch
    {
        > 0 => $"+{semitones:0} st",
        < 0 => $"{semitones:0} st",
        _ => "0 st",
    };

    private void ApplyProfileAiVoice(Profile p)
    {
        if (p.AiVoicePitch is float pitch) sliderAiVoicePitch.Value = pitch;
        if (p.AiVoiceIndexRate is float rate) sliderAiVoiceIndex.Value = rate;
        _ = AiController.ApplyProfileAsync(p, canAsk: AiWindowSeen);
    }

    /// <summary>
    /// Loads the AI voice after start-up if it was on when MicFX closed. Until then, and if it
    /// cannot run, the engine is silent (see <see cref="ApplyAiVoiceSettingsToUi"/>).
    /// </summary>
    private void ResumeAiVoice() => _ = AiController.ResumeAsync();

    private void AiVoice_Changed(object sender, RoutedEventArgs e)
    {
        if (initializing || aiUiUpdating) return;
        if (chkAiVoice.IsChecked == true) _ = AiController.SwitchOnAsync();
        else AiController.SwitchOff();
    }

    private AiDownloadAnswer ConfirmAiDownloads(IReadOnlyList<FileSet> missing)
    {
        bool nvidia = missing.Any(s => s.Folder == AiVoiceFiles.Cuda.Folder);
        var lines = missing.Select(s => $"  •  {s.Title}: {s.DownloadSize / 1_000_000} MB");
        string text = "The AI voice needs these downloads, once:\n\n" + string.Join("\n", lines) +
                      $"\n\nThey are saved in {Path.Combine(AppSettings.SettingsDir, "ai")}.";
        if (nvidia)
        {
            text += "\n\nThe NVIDIA CUDA and cuDNN libraries are NVIDIA's proprietary software. They are downloaded " +
                    "directly from NVIDIA under NVIDIA's license; MicFX does not distribute them. The license:\n" +
                    $"  {AiVoiceFiles.CudaLicenseUrl}\n  {AiVoiceFiles.CudnnLicenseUrl}\n\n" +
                    "Yes: accept NVIDIA's license and download everything (needs NVIDIA driver 580 or newer).\n" +
                    "No: skip the NVIDIA files and run the AI voice on the CPU (it may be too slow).\n" +
                    "Cancel: download nothing.";
            return MessageBox.Show(this, text, "MicFX — AI voice downloads", MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
            {
                MessageBoxResult.Yes => AiDownloadAnswer.Everything,
                MessageBoxResult.No => AiDownloadAnswer.WithoutNvidia,
                _ => AiDownloadAnswer.Cancel,
            };
        }
        return MessageBox.Show(this, text + "\n\nDownload now?", "MicFX — AI voice downloads", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK
            ? AiDownloadAnswer.Everything
            : AiDownloadAnswer.Cancel;
    }

    /// <summary>Frees the model (and GPU memory) once the voice has been off for a minute.</summary>
    private void ScheduleAiUnload()
    {
        if (settings.AiVoiceEnabled || aiHost == null || aiHost.State == AiVoiceState.Off)
        {
            aiUnloadTimer?.Stop();
            return;
        }
        if (aiUnloadTimer == null)
        {
            aiUnloadTimer = new DispatcherTimer { Interval = AiUnloadAfter };
            aiUnloadTimer.Tick += (_, _) =>
            {
                aiUnloadTimer.Stop();
                _ = AiController.UnloadIfOffAsync();
            };
        }
        if (!aiUnloadTimer.IsEnabled) aiUnloadTimer.Start();
    }

    /// <summary>Shows the settings and the controller's state on the VOICE card.</summary>
    private void UpdateAiVoiceUi()
    {
        bool on = settings.AiVoiceEnabled;
        aiUiUpdating = true;
        chkAiVoice.IsChecked = on;
        aiUiUpdating = false;

        string? model = settings.AiVoiceModelPath;
        txtAiVoiceModel.Text = string.IsNullOrEmpty(model) ? "No voice model" : Path.GetFileNameWithoutExtension(model);
        int delayMs = aiHost?.DelayMs is > 0 and var ms ? ms
            : AiVoiceDelays.Ms(AiVoiceController.DelayOf(settings), AiVoiceController.QualityOf(settings));
        lblAiVoiceDelay.Text = on ? $"+{delayMs} ms" : "";
        bool hasIndex = AiVoiceController.IndexOf(settings) != null;
        sliderAiVoiceIndex.IsEnabled = hasIndex;
        lblAiVoiceIndex.Text = hasIndex ? $"{sliderAiVoiceIndex.Value * 100:0}%" : "no .index file";
        progressAiVoice.Visibility = AiController.DownloadedPart != null ? Visibility.Visible : Visibility.Collapsed;
        progressAiVoice.Value = AiController.DownloadedPart ?? 0;

        if (aiHost?.Stream != aiSeenStream)
        {
            aiSeenStream = aiHost?.Stream;
            aiSeenMisses = aiSeenStream?.MissedBlocks ?? 0;
            aiWarningUntil = DateTime.MinValue;
        }
        if (on)
        {
            aiStatusTimer ??= CreateAiStatusTimer();
            aiStatusTimer.Start();
        }
        else
        {
            aiStatusTimer?.Stop();
        }
        ScheduleAiUnload();
        UpdateAiStatus();
        RefreshRunningStatus();
    }

    private DispatcherTimer CreateAiStatusTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => UpdateAiStatus();
        return timer;
    }

    private void UpdateAiStatus()
    {
        var (text, warn) = AiController.Card;
        bool running = settings.AiVoiceEnabled && text.Length == 0 && aiHost is { State: AiVoiceState.Running, Stream: not null, Fault: null };
        bool behind = running && UpdateAiRunningStatus(aiHost!.Stream!);
        if (!running) ShowAiStatus(text, warn);

        // The engine writes its own status whenever it starts, which must not cover why the
        // mic is muted; and a problem that is over must not stay in the status line.
        if (AiController.Problem is { } problem)
        {
            if (engine.IsRunning && txtStatus.Text == runningStatus) txtStatus.Text = aiNotified = problem;
        }
        else if (aiNotified.Length > 0 && (!settings.AiVoiceEnabled || running && !behind))
        {
            if (txtStatus.Text == aiNotified)
                txtStatus.Text = engine.IsRunning ? runningStatus : waitingForMic ? "Waiting for the microphone." : "Stopped";
            aiNotified = "";
        }
    }

    /// <summary>
    /// Time per block against the block length, or a warning while it cannot keep up
    /// (then it returns true).
    /// </summary>
    private bool UpdateAiRunningStatus(VoiceStream stream)
    {
        long misses = stream.MissedBlocks;
        if (misses != aiSeenMisses)
        {
            if (!aiDropoutNotified)
            {
                aiDropoutNotified = true;
                NotifyAiProblem("AI voice can't keep up: it is muted until it does. A longer delay in Settings gives it more room.");
            }
            aiSeenMisses = misses;
            aiWarningUntil = DateTime.UtcNow + AiWarningHold;
        }
        if (engine.IsRunning && !stream.IsLive || DateTime.UtcNow < aiWarningUntil)
        {
            ShowAiStatus("Can't keep up: the voice is muted until it does. Choose a longer delay in Settings, " +
                         "or give the GPU more room.", warn: true);
            return true;
        }
        // Spare time: how long before its turn to play a block was ready (the real
        // limit is the allowance minus the audio read size, so this is the honest figure).
        string where = aiHost!.Backend == AiBackend.Cuda ? "GPU" : "CPU";
        float ms = stream.LastComputeMs;
        float spare = stream.MinRecentHeadroomMs;
        string text = ms <= 0 ? $"Running on the {where}"
            : float.IsNaN(spare) ? $"{where}: {ms:0} ms per block"
            : $"{where}: {ms:0} ms per block, {Math.Max(0, spare):0} ms to spare";
        // A note from loading (why the GPU is not used) stays in front while it runs.
        string note = aiHost!.Status;
        ShowAiStatus(note.Length > 0 ? $"{note} {text}" : text, warn: note.Length > 0);
        return false;
    }

    /// <summary>
    /// Puts an AI voice problem in the main status line too, and in a tray balloon
    /// while the window is hidden or minimized, so a muted mic never goes unexplained.
    /// </summary>
    private void NotifyAiProblem(string text)
    {
        txtStatus.Text = aiNotified = text;
        AiHost.Log.Write(text);
        if (!AiWindowSeen)
            trayIcon?.ShowBalloonTip(5000, "MicFX — AI voice", text, System.Windows.Forms.ToolTipIcon.Warning);
    }

    private void ShowAiStatus(string text, bool warn)
    {
        txtAiVoiceStatus.Text = text;
        txtAiVoiceStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        txtAiVoiceStatus.Foreground = (Brush)FindResource(warn ? "ErrorBrush" : "SubtleTextBrush");
    }

    private void AiVoiceLoad_Click(object sender, RoutedEventArgs e)
    {
        if (!ChooseVoiceModel()) return;
        if (settings.AiVoiceEnabled) _ = AiController.ChangedAsync();
        else chkAiVoice.IsChecked = true; // its handler starts the voice
    }

    /// <summary>Asks for a voice model; true when one was chosen.</summary>
    private bool ChooseVoiceModel()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Load a voice model — only voices you have the right to use",
            Filter = "Voice models and their indexes (*.onnx;*.index)|*.onnx;*.index|RVC models before conversion (*.pth)|*.pth",
        };
        if (!string.IsNullOrEmpty(settings.AiVoiceModelPath))
            dialog.InitialDirectory = Path.GetDirectoryName(settings.AiVoiceModelPath);
        if (dialog.ShowDialog(this) != true) return false;
        if (dialog.FileName.EndsWith(".pth", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this,
                "MicFX runs voice models in ONNX format. Convert the .pth file first with tools/convert_rvc.py " +
                "from the MicFX source code; the README explains the steps.",
                "MicFX — voice model", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (dialog.FileName.EndsWith(".index", StringComparison.OrdinalIgnoreCase))
        {
            settings.AiVoiceIndexPath = dialog.FileName;
            UpdateAiVoiceUi();
            if (!string.IsNullOrEmpty(settings.AiVoiceModelPath)) return true;
            ShowAiStatus("Index chosen; now load the voice model (.onnx).", warn: false);
            return false;
        }
        settings.AiVoiceModelPath = dialog.FileName;
        settings.AiVoiceIndexPath = null; // use the index next to the new model, if any
        UpdateAiVoiceUi();
        return true;
    }

    private void AiVoicePitch_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (lblAiVoicePitch == null) return;
        lblAiVoicePitch.Text = PitchLabel(e.NewValue);
        if (initializing || aiUiUpdating) return;
        settings.AiVoicePitch = (float)e.NewValue;
        if (aiHost != null) aiHost.Pitch = (float)e.NewValue;
    }

    private void AiVoiceIndex_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (lblAiVoiceIndex == null) return;
        if (sliderAiVoiceIndex.IsEnabled) lblAiVoiceIndex.Text = $"{e.NewValue * 100:0}%";
        if (initializing || aiUiUpdating) return;
        settings.AiVoiceIndexRate = (float)e.NewValue;
        if (aiHost != null) aiHost.IndexRate = (float)e.NewValue;
    }

    private void AiVoiceSetup_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (initializing || aiUiUpdating || comboAiBackend == null || comboAiDelay == null || comboAiQuality == null) return;
        settings.AiVoiceQuality = (comboAiQuality.SelectedItem as ComboBoxItem)?.Tag as string ?? "Standard";
        settings.AiVoiceBackend = (comboAiBackend.SelectedItem as ComboBoxItem)?.Tag as string ?? "Cuda";
        settings.AiVoiceDelay = (comboAiDelay.SelectedItem as ComboBoxItem)?.Tag as string ?? "Normal";
        _ = AiController.ChangedAsync();
    }

    private void AiVoiceLog_Click(object sender, RoutedEventArgs e)
    {
        string path = AiHost.Log.Path!;
        if (!File.Exists(path)) AiHost.Log.Write("Log opened");
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowAiStatus("Could not open the log: " + ex.Message, warn: true);
        }
    }
}
