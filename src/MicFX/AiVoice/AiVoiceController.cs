using System.IO;
using MicFX.Audio;
using MicFX.Models;

namespace MicFX.AiVoice;

/// <summary>What the user answered when asked about the downloads.</summary>
public enum AiDownloadAnswer
{
    /// <summary>Download nothing.</summary>
    Cancel,

    /// <summary>Skip NVIDIA's files and run on the CPU.</summary>
    WithoutNvidia,

    /// <summary>Download everything that was listed.</summary>
    Everything,
}

/// <summary>What <see cref="AiVoiceController"/> needs from the window and the audio engine.</summary>
public interface IAiVoiceWindow
{
    /// <summary>
    /// Sends the voice through the AI voice stage or past it. On with a null stream is silence.
    /// </summary>
    void Play(bool on, VoiceStream? stream);

    /// <summary>Asks for a voice model and puts it in the settings; false when the user cancelled.</summary>
    bool ChooseModel();

    AiDownloadAnswer ConfirmDownloads(IReadOnlyList<FileSet> missing);

    /// <summary>Tells the user about a problem even when the window is hidden.</summary>
    void Notify(string problem);

    /// <summary>Shows the controller's state again after it changed.</summary>
    void Refresh();

    /// <summary>Runs an action on the UI thread.</summary>
    void Post(Action action);
}

/// <summary>
/// Decides when the AI voice loads, what it loads and what is heard meanwhile.
///
/// One rule comes before everything else: while the user has the AI voice on
/// (<see cref="AppSettings.AiVoiceEnabled"/>), the real voice never goes out.
/// Whatever is missing or fails, the mic stays muted and the user is told,
/// until the AI voice runs or they switch it off. Only two things switch it
/// off: the user, and cancelling a dialog that switching it on had just opened.
///
/// All work goes through one loop. A change that arrives while it is busy
/// (loading, downloading, or waiting in a dialog) is remembered, and the loop
/// compares what is loaded with what is wanted again before it stops.
///
/// Everything here runs on the UI thread, so there are no locks; the host's
/// events are posted to it.
/// </summary>
public sealed class AiVoiceController
{
    /// <summary>A model that stops again this soon after it was reloaded is not reloaded once more.</summary>
    public static readonly TimeSpan SoonAfterReload = TimeSpan.FromMinutes(2);

    private const string TryAgain = "Switch AI voice off and on to try again, or leave it off to use your own voice.";
    private const string DownloadThem = "Switch AI voice off and on to download them, or leave it off to use your own voice.";
    private const string LoadModel = "Load a voice model, or switch AI voice off to use your own voice.";

    /// <summary>Why the voice is being set up, in rising order of what may be asked.</summary>
    private enum Cause
    {
        /// <summary>MicFX started, or nobody is looking at the window: no dialogs.</summary>
        Unattended,

        /// <summary>The user changed the model or a setting: asks before downloading.</summary>
        Changed,

        /// <summary>The user switched the voice on: also asks for a model, and cancelling switches it off again.</summary>
        SwitchedOn,
    }

    private sealed record Config(string Model, AiBackend Backend, AiVoiceDelay Delay, AiVoiceQuality Quality, string? Index);

    private readonly AppSettings settings;
    private readonly IAiVoiceWindow window;
    private readonly Func<IAiVoiceHost> createHost;
    private readonly Func<DateTime> now;
    private readonly HashSet<string> agreed = new(); // folders of the downloads the user said yes to

    private IAiVoiceHost? host;
    private Config? loaded;
    private Cause? next;       // a change that has not been looked at yet
    private bool working;      // the loop is running
    private bool audible;      // the loaded voice may be heard
    private bool skipNvidia;   // the user chose the CPU over NVIDIA's downloads
    private DateTime? reloaded;
    private CancellationTokenSource? download;
    private FileSet? downloading;
    private string downloadText = "";
    private string note = "";  // shown while the voice is off

    /// <param name="createHost">Called when the voice is first switched on, so MicFX starts without it.</param>
    public AiVoiceController(AppSettings settings, IAiVoiceWindow window, Func<IAiVoiceHost> createHost, Func<DateTime>? now = null)
    {
        this.settings = settings;
        this.window = window;
        this.createHost = createHost;
        this.now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>The user's setting; the check box shows it.</summary>
    public bool On => settings.AiVoiceEnabled;

    /// <summary>Why the AI voice is on but muted, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>How far the running download is (0..1), or null.</summary>
    public double? DownloadedPart { get; private set; }

    /// <summary>
    /// The line for the VOICE card. Empty while the voice runs: the window shows
    /// the time per block then.
    /// </summary>
    public (string Text, bool Warn) Card =>
        downloading != null ? (downloadText, false)
        : !On ? (note, false)
        : Problem != null ? (Problem, true)
        : host is { State: AiVoiceState.Loading } ? (host.Status, false)
        : ("", false);

    public static AiBackend BackendOf(AppSettings s) => s.AiVoiceBackend == "Cpu" ? AiBackend.Cpu : AiBackend.Cuda;

    public static AiVoiceDelay DelayOf(AppSettings s) => Enum.TryParse<AiVoiceDelay>(s.AiVoiceDelay, out var d) ? d : AiVoiceDelay.Normal;

    public static AiVoiceQuality QualityOf(AppSettings s) => Enum.TryParse<AiVoiceQuality>(s.AiVoiceQuality, out var q) ? q : AiVoiceQuality.Standard;

    /// <summary>The .index file the chosen model uses, or null.</summary>
    public static string? IndexOf(AppSettings s) =>
        string.IsNullOrEmpty(s.AiVoiceModelPath) ? null : AiVoiceHost.FindIndex(s.AiVoiceModelPath, s.AiVoiceIndexPath);

    // ---- What the window calls -------------------------------------------------

    /// <summary>
    /// Hands the saved setting to the engine. Must run before the engine starts, or the
    /// real voice goes out until the model has loaded.
    /// </summary>
    public void BeforeEngineStart() => Play();

    /// <summary>Loads the voice if it was on when MicFX closed. Opens no dialogs.</summary>
    public Task ResumeAsync() => On ? RequestAsync(Cause.Unattended) : Task.CompletedTask;

    public Task SwitchOnAsync()
    {
        MuteAndSwitchOn();
        return RequestAsync(Cause.SwitchedOn);
    }

    /// <summary>The user wants their own voice back. Stops a download; a model that is loading finishes unheard.</summary>
    public void SwitchOff() => SwitchOff("");

    /// <summary>The model, its index or a setting that needs a reload was changed.</summary>
    public Task ChangedAsync()
    {
        if (On) return RequestAsync(Cause.Changed);
        note = "";
        window.Refresh();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Takes the model, its index and the switch from a profile. An index belongs to one
    /// model, so the current one never stays when the model changes. Profiles from before
    /// 1.12 have no AI voice settings and leave it as it is.
    /// </summary>
    /// <param name="canAsk">The window is in front of the user; false opens no dialogs.</param>
    public Task ApplyProfileAsync(Profile profile, bool canAsk)
    {
        if (!string.IsNullOrEmpty(profile.AiVoiceModelPath))
        {
            bool sameModel = string.Equals(profile.AiVoiceModelPath, settings.AiVoiceModelPath, StringComparison.OrdinalIgnoreCase);
            settings.AiVoiceModelPath = profile.AiVoiceModelPath;
            if (profile.AiVoiceIndexPath != null)
                settings.AiVoiceIndexPath = profile.AiVoiceIndexPath.Length > 0 ? profile.AiVoiceIndexPath : null;
            else if (!sameModel)
                settings.AiVoiceIndexPath = null;
        }

        if (profile.AiVoiceEnabled == false && On) SwitchOff();
        else if (profile.AiVoiceEnabled == true && !On) MuteAndSwitchOn();

        if (On) return RequestAsync(canAsk ? Cause.Changed : Cause.Unattended);
        window.Refresh();
        return Task.CompletedTask;
    }

    /// <summary>Frees the model (and GPU memory) if the voice is still off.</summary>
    public async Task UnloadIfOffAsync()
    {
        if (On || working || host == null) return;
        loaded = null;
        skipNvidia = false; // ask again next time
        await host.UnloadAsync();
    }

    // ---- State -------------------------------------------------------------------

    private void Play() => window.Play(On, audible ? host?.Stream : null);

    private void MuteAndSwitchOn()
    {
        settings.AiVoiceEnabled = true;
        audible = false; // until it is known that the loaded voice is the wanted one
        note = "";
        Play();
    }

    private void SwitchOff(string why)
    {
        settings.AiVoiceEnabled = false;
        note = why;
        next = null;
        Problem = null;
        reloaded = null;
        agreed.Clear();
        Play();
        download?.Cancel();
        window.Refresh();
    }

    /// <summary>
    /// The voice cannot run: keeps the real voice in and says so, with the reason and what
    /// to do. That it is muted comes first, because Windows cuts long tray balloons.
    /// </summary>
    private void StayMuted(string why, string whatToDo)
    {
        audible = false;
        Problem = $"You are muted. {Sentence(why)} {whatToDo}";
        Play();
        window.Notify(Problem);
        window.Refresh();
    }

    private void LetHear()
    {
        audible = true;
        Problem = null;
        Play();
    }

    private static string Sentence(string text) => text.Length == 0 || ".!?".Contains(text[^1]) ? text : text + ".";

    private IAiVoiceHost Host
    {
        get
        {
            if (host == null)
            {
                host = createHost();
                host.Changed += () => window.Post(OnHostChanged);
            }
            return host;
        }
    }

    /// <summary>The model stopped while running, and that has not been dealt with yet.</summary>
    private bool Faulted => Problem == null && host?.Fault != null;

    private void OnHostChanged()
    {
        Play();
        if (On && Faulted)
        {
            if (!working) _ = WorkAsync();
            else if (downloading != null) StayMuted($"The AI voice stopped: {host!.Fault}", "It is loaded again after the download.");
        }
        window.Refresh();
    }

    // ---- The loop ------------------------------------------------------------------

    private Task RequestAsync(Cause cause)
    {
        if (next == null || cause > next) next = cause;
        window.Refresh(); // the new choice shows at once, whatever the loop is doing
        if (!working) return WorkAsync();

        // Busy: the loop looks again when it is done. A download the new choice has no use for need not finish.
        if (downloading != null && Host.MissingFiles(BackendOf(settings)).All(s => s.Folder != downloading.Folder))
            download?.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>True when the user changed or switched something since this pass started.</summary>
    private bool Superseded => !On || next != null;

    private async Task WorkAsync()
    {
        working = true;
        try
        {
            while (On && (next != null || Faulted))
            {
                try
                {
                    if (next is { } cause)
                    {
                        next = null;
                        await BringUpAsync(cause);
                    }
                    else
                    {
                        await ReloadAfterFaultAsync();
                    }
                }
                catch (Exception ex)
                {
                    loaded = null;
                    if (!Superseded) StayMuted("AI voice could not start: " + ex.Message, TryAgain);
                }
            }
        }
        finally
        {
            working = false;
            next = null;
            window.Refresh();
        }
    }

    /// <summary>
    /// One automatic reload: many failures pass (another program took the GPU's memory for
    /// a moment). One that comes back soon would only repeat, so then the user decides.
    /// </summary>
    private async Task ReloadAfterFaultAsync()
    {
        string fault = Host.Fault!;
        loaded = null;
        if (reloaded is { } at && now() - at < SoonAfterReload)
        {
            StayMuted($"The AI voice stopped again: {fault}", TryAgain);
            await Host.UnloadAsync(); // it may be the GPU memory that is short
            return;
        }
        reloaded = now();
        window.Notify($"You are muted while the AI voice is loaded again. It stopped: {Sentence(fault)}");
        await BringUpAsync(Cause.Unattended);
    }

    /// <summary>
    /// Makes the wanted voice heard: finds the model, downloads what is missing, loads.
    /// Returns early when the user changed something meanwhile; the loop then starts over.
    /// </summary>
    private async Task BringUpAsync(Cause cause)
    {
        if (!File.Exists(settings.AiVoiceModelPath))
        {
            if (cause == Cause.SwitchedOn)
            {
                bool chosen = window.ChooseModel();
                if (Superseded) return;
                if (!chosen)
                {
                    SwitchOff(string.IsNullOrEmpty(settings.AiVoiceModelPath) ? "Load a voice model first." : NoModel());
                    return;
                }
            }
            if (!File.Exists(settings.AiVoiceModelPath))
            {
                StayMuted(NoModel(), LoadModel);
                return;
            }
        }

        var backend = BackendOf(settings);
        if (backend == AiBackend.Cpu) skipNvidia = false;
        string? gpu = null;
        if (backend == AiBackend.Cuda && (skipNvidia || (gpu = Host.GpuProblem()) != null)) backend = AiBackend.Cpu;

        var missing = Host.MissingFiles(backend);
        var ask = missing.Where(s => !agreed.Contains(s.Folder)).ToList();
        if (ask.Count > 0)
        {
            var needed = Host.MissingFiles(AiBackend.Cpu); // whatever it runs on
            var answer = cause == Cause.Unattended ? AiDownloadAnswer.Cancel : window.ConfirmDownloads(ask);
            if (answer == AiDownloadAnswer.Everything)
            {
                if (missing.Count > needed.Count) settings.AiVoiceNvidiaAccepted = true;
            }
            else
            {
                if (answer == AiDownloadAnswer.Cancel)
                {
                    if (Superseded) return;
                    if (cause == Cause.SwitchedOn)
                    {
                        SwitchOff("");
                        return;
                    }
                    if (needed.Any(s => !agreed.Contains(s.Folder)))
                    {
                        StayMuted("The AI voice files are not downloaded.", DownloadThem);
                        return;
                    }
                    gpu = "its files are not downloaded."; // only NVIDIA's are missing, so it can run on the CPU
                }
                if (cause != Cause.Unattended) skipNvidia = true; // answered; do not ask at every change
                backend = AiBackend.Cpu;
                missing = needed;
            }
            foreach (var set in missing) agreed.Add(set.Folder);
            if (Superseded) return;
        }
        if (missing.Count > 0 && !await DownloadAsync(missing)) return;

        var wanted = new Config(settings.AiVoiceModelPath!, backend, DelayOf(settings), QualityOf(settings), IndexOf(settings));
        if (loaded == wanted && Host is { State: AiVoiceState.Running, Fault: null })
        {
            LetHear();
            return;
        }

        loaded = null;
        audible = false;
        Problem = null;
        Play();
        Host.Pitch = settings.AiVoicePitch;
        Host.IndexRate = settings.AiVoiceIndexRate;
        bool ok = await Host.LoadAsync(wanted.Model, wanted.Backend, wanted.Delay,
            gpu != null ? $"NVIDIA GPU not used: {gpu} Running on the CPU." : null, wanted.Quality, wanted.Index);
        if (ok) loaded = wanted;
        if (Superseded) return;
        if (ok) LetHear();
        else StayMuted("AI voice could not start: " + Host.Status, TryAgain);
    }

    private string NoModel() => string.IsNullOrEmpty(settings.AiVoiceModelPath)
        ? "No voice model is loaded."
        : $"Voice model not found: {settings.AiVoiceModelPath}.";

    /// <summary>True when everything is installed and nothing was changed meanwhile.</summary>
    private async Task<bool> DownloadAsync(IReadOnlyList<FileSet> sets)
    {
        var cancel = download = new CancellationTokenSource();
        try
        {
            foreach (var set in sets)
            {
                downloading = set;
                ShowProgress(set, default);
                await Host.InstallAsync(new[] { set }, new PerMegabyte(p => window.Post(() =>
                {
                    if (downloading == set) ShowProgress(set, p);
                })), cancel.Token);
                if (Superseded) return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (!On) note = "Download stopped; it continues from there next time.";
            return false;
        }
        catch (Exception ex)
        {
            // The downloader gives up on a server that stops answering with a cancellation of its own.
            string why = ex is OperationCanceledException ? "the server stopped answering" : ex.Message;
            if (!Superseded) StayMuted("Download failed: " + why, TryAgain);
            return false;
        }
        finally
        {
            download = null;
            downloading = null;
            DownloadedPart = null;
            window.Refresh();
        }
    }

    private void ShowProgress(FileSet set, DownloadProgress p)
    {
        DownloadedPart = p.Total > 0 ? (double)p.Done / p.Total : 0;
        downloadText = $"Downloading {set.Title}: {p.Done / 1_000_000} of {(p.Total > 0 ? p.Total : set.DownloadSize) / 1_000_000} MB";
        window.Refresh();
    }

    /// <summary>Passes on one report per megabyte, on the caller's thread; the downloader sends one per 64 KB.</summary>
    private sealed class PerMegabyte(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        private long last = -1;

        public void Report(DownloadProgress value)
        {
            long mb = value.Done / 1_000_000;
            if (Interlocked.Exchange(ref last, mb) != mb) report(value);
        }
    }
}
