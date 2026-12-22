using MicFX.AiVoice;
using MicFX.Audio;
using MicFX.Models;
using Xunit;

namespace MicFX.Tests;

/// <summary>
/// What loads when, and what is heard meanwhile, with a fake host and window. Loads and
/// downloads finish when the test says so, and everything runs on the test's thread.
/// </summary>
public class AiVoiceControllerTests : IDisposable
{
    private static readonly FileSet Helpers = new("helpers", "Helper models", new[] { new PinnedFile("h.onnx", "https://example.test/h", 5_000_000, "") });
    private static readonly FileSet Nvidia = new("nvidia", "NVIDIA libraries", new[] { new PinnedFile("n.dll", "https://example.test/n", 9_000_000, "") });

    private readonly string root = Path.Combine(Path.GetTempPath(), "micfx-control-" + Guid.NewGuid().ToString("N"));
    private readonly AppSettings settings = new();
    private readonly FakeHost host = new();
    private readonly FakeWindow window;
    private readonly AiVoiceController voice;
    private readonly string modelA, modelB;
    private DateTime time = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public AiVoiceControllerTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "a"));
        Directory.CreateDirectory(Path.Combine(root, "b"));
        modelA = NewFile("a", "A.onnx");
        modelB = NewFile("b", "B.onnx");
        settings.AiVoiceModelPath = modelA;
        window = new FakeWindow(settings);
        voice = new AiVoiceController(settings, window, () => host, () => time);
        window.Controller = voice;
    }

    public void Dispose() => Directory.Delete(root, true);

    private string NewFile(string folder, string name)
    {
        string path = Path.Combine(root, folder, name);
        File.WriteAllText(path, "");
        return path;
    }

    // ---- The fakes --------------------------------------------------------------------

    private sealed class Silent : IVoiceConverter
    {
        public int ContextSamples => 0;
        public void Convert(ReadOnlySpan<float> context, Span<float> output, bool continuous) => output.Clear();
    }

    private sealed record Load(string Model, AiBackend Backend, AiVoiceDelay Delay, AiVoiceQuality Quality, string? Index, string? Note);

    private sealed class FakeHost : IAiVoiceHost
    {
        private TaskCompletionSource<string?>? load;
        private TaskCompletionSource? install;
        private IProgress<DownloadProgress>? progress;

        public readonly HashSet<string> Installed = new() { Helpers.Folder, Nvidia.Folder };
        public readonly List<Load> Loads = new();
        public readonly List<string> Installs = new();
        public int Unloads;
        public string? NoGpu;
        public Exception? Throws;

        public event Action? Changed;
        public AiVoiceState State { get; private set; }
        public string Status { get; private set; } = "";
        public VoiceStream? Stream { get; private set; }
        public string? Fault { get; private set; }
        public float Pitch { get; set; }
        public float IndexRate { get; set; }
        public bool Loading => load != null;
        public bool Installing => install != null;

        public string? GpuProblem() => NoGpu;

        public IReadOnlyList<FileSet> MissingFiles(AiBackend backend) =>
            new[] { Helpers, Nvidia }.Where(s => !Installed.Contains(s.Folder) && (s != Nvidia || backend == AiBackend.Cuda)).ToList();

        public async Task InstallAsync(IEnumerable<FileSet> sets, IProgress<DownloadProgress>? progress, CancellationToken cancel)
        {
            foreach (var set in sets)
            {
                Installs.Add(set.Folder);
                this.progress = progress;
                install = new TaskCompletionSource();
                using (cancel.Register(() => install?.TrySetCanceled(cancel)))
                {
                    try { await install.Task; }
                    finally { install = null; }
                }
                Installed.Add(set.Folder);
            }
        }

        public void Downloaded(long done, long total) => progress!.Report(new DownloadProgress("", done, total));
        public void FinishDownload() => install!.SetResult();
        public void FailDownload(Exception ex) => install!.SetException(ex);

        public async Task<bool> LoadAsync(string modelPath, AiBackend backend, AiVoiceDelay delay, string? note = null,
            AiVoiceQuality quality = AiVoiceQuality.Standard, string? indexPath = null)
        {
            Assert.Null(load); // one at a time
            Loads.Add(new Load(modelPath, backend, delay, quality, indexPath, note));
            if (Throws != null) throw Throws;
            Detach();
            Set(AiVoiceState.Loading, "Loading " + Path.GetFileNameWithoutExtension(modelPath) + "...");
            load = new TaskCompletionSource<string?>();
            string? error = await load.Task;
            load = null;
            if (error == null) Stream = new VoiceStream(VoiceTiming.FromMs(100, 60), new Silent());
            Set(error == null ? AiVoiceState.Running : AiVoiceState.Failed, error ?? note ?? "");
            return error == null;
        }

        public void FinishLoad(string? error = null) => load!.SetResult(error);

        public Task UnloadAsync()
        {
            Unloads++;
            Detach();
            Set(AiVoiceState.Off, "");
            return Task.CompletedTask;
        }

        /// <summary>The model throws while running.</summary>
        public void Fail(string why)
        {
            Fault = why;
            Changed?.Invoke();
        }

        private void Detach()
        {
            Stream = null;
            Fault = null;
            Changed?.Invoke();
        }

        private void Set(AiVoiceState state, string status)
        {
            State = state;
            Status = status;
            Changed?.Invoke();
        }
    }

    private sealed class FakeWindow : IAiVoiceWindow
    {
        private readonly AppSettings settings;
        public AiVoiceController? Controller;
        public Func<bool> Choose = () => throw new InvalidOperationException("asked for a model");
        public Func<IReadOnlyList<FileSet>, AiDownloadAnswer> Confirm = _ => throw new InvalidOperationException("asked about downloads");
        public readonly List<string> Notified = new();
        public bool On;
        public VoiceStream? Stream;

        public FakeWindow(AppSettings settings) => this.settings = settings;

        /// <summary>What the other end hears.</summary>
        public string Heard => !On ? "real voice" : Stream == null || Stream.Fault != null ? "nothing" : "AI voice";

        public void Play(bool on, VoiceStream? stream)
        {
            On = on;
            Stream = stream;
            Check();
        }

        // The rule, at every point where the user could notice: on means the real voice is held back.
        private void Check() => Assert.Equal(settings.AiVoiceEnabled, On);

        public bool ChooseModel()
        {
            Check();
            return Choose();
        }

        public AiDownloadAnswer ConfirmDownloads(IReadOnlyList<FileSet> missing)
        {
            Check();
            return Confirm(missing);
        }

        public void Notify(string problem)
        {
            Check();
            Notified.Add(problem);
        }

        public void Refresh() => Check();
        public void Post(Action action) => action();
    }

    /// <summary>Starts MicFX as the window does.</summary>
    private void StartUp()
    {
        voice.BeforeEngineStart();
        Check(voice.ResumeAsync());
    }

    private void SwitchOn() => Check(voice.SwitchOnAsync());
    private void Changed() => Check(voice.ChangedAsync());
    private void Apply(Profile profile, bool canAsk = true) => Check(voice.ApplyProfileAsync(profile, canAsk));

    /// <summary>The controller reports failures itself; its tasks never carry one.</summary>
    private static void Check(Task task) => Assert.False(task.IsFaulted, task.Exception?.ToString());

    private void Running(string model)
    {
        Assert.True(settings.AiVoiceEnabled);
        Assert.False(host.Loading);
        Assert.Equal(model, host.Loads[^1].Model);
        Assert.Equal("AI voice", window.Heard);
        Assert.Same(host.Stream, window.Stream);
        Assert.Null(voice.Problem);
        Assert.Equal(("", false), voice.Card);
    }

    /// <summary>On but not running: silent, and explained in the status line and on the card.</summary>
    private void MutedBecause(string why)
    {
        Assert.True(settings.AiVoiceEnabled); // saved as on, so the next start tries again
        Assert.Equal("nothing", window.Heard);
        Assert.Contains(why, voice.Problem);
        Assert.StartsWith("You are muted.", voice.Problem);
        Assert.Equal(voice.Problem, window.Notified[^1]);
        Assert.Equal((voice.Problem!, true), voice.Card);
    }

    private void SwitchOnAndLoad()
    {
        SwitchOn();
        host.FinishLoad();
        Running(modelA);
    }

    // ---- Start-up ----------------------------------------------------------------------

    [Fact]
    public void StartUp_WithTheVoiceOn_IsSilentUntilTheModelRuns()
    {
        settings.AiVoiceEnabled = true;
        voice.BeforeEngineStart();
        Assert.Equal("nothing", window.Heard); // the engine starts now
        Check(voice.ResumeAsync());
        Assert.Equal("nothing", window.Heard);
        Assert.Equal(("Loading A...", false), voice.Card);
        host.FinishLoad();
        Running(modelA);
        Assert.Empty(window.Notified);
    }

    [Fact]
    public void StartUp_WithTheVoiceOff_LoadsNothing()
    {
        StartUp();
        Assert.Equal("real voice", window.Heard);
        Assert.Empty(host.Loads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartUp_WithoutTheModel_StaysMutedAndSaysSo(bool hadOne)
    {
        settings.AiVoiceEnabled = true;
        settings.AiVoiceModelPath = hadOne ? Path.Combine(root, "gone.onnx") : null;
        StartUp();
        MutedBecause(hadOne ? "gone.onnx" : "No voice model");

        // Loading a model brings the voice; no need to switch off and on.
        settings.AiVoiceModelPath = modelB;
        Changed();
        host.FinishLoad();
        Running(modelB);
    }

    [Fact]
    public void StartUp_WithoutTheDownloads_StaysMutedAndSaysSo()
    {
        settings.AiVoiceEnabled = true;
        host.Installed.Clear();
        StartUp();
        MutedBecause("not downloaded");
        Assert.Empty(host.Installs);

        voice.SwitchOff();
        Assert.Equal("real voice", window.Heard);
        Assert.Null(voice.Problem);
        Assert.Equal(("", false), voice.Card);
    }

    [Fact]
    public void StartUp_WithoutNvidiasFiles_RunsOnTheCpuAndSaysSo()
    {
        // The user answered "No" to NVIDIA's files the last time.
        settings.AiVoiceEnabled = true;
        host.Installed.Remove(Nvidia.Folder);
        StartUp();
        Assert.Equal(AiBackend.Cpu, host.Loads[0].Backend);
        Assert.Contains("not downloaded", host.Loads[0].Note);
        host.FinishLoad();
        Running(modelA);

        // Switching it off and on offers the files again.
        voice.SwitchOff();
        window.Confirm = missing =>
        {
            Assert.Equal(new[] { Nvidia }, missing);
            return AiDownloadAnswer.Everything;
        };
        SwitchOn();
        host.FinishDownload();
        Assert.Equal(AiBackend.Cuda, host.Loads[1].Backend);
        host.FinishLoad();
        Running(modelA);
    }

    // ---- Switching on, dialogs and downloads -----------------------------------------------

    [Fact]
    public void FirstUse_IsSilentWhileAskingDownloadingAndLoading()
    {
        host.Installed.Clear();
        voice.BeforeEngineStart();
        Assert.Equal("real voice", window.Heard);
        window.Confirm = missing =>
        {
            Assert.Equal("nothing", window.Heard);
            Assert.Equal(new[] { Helpers, Nvidia }, missing);
            return AiDownloadAnswer.Everything;
        };
        SwitchOn();
        Assert.True(settings.AiVoiceNvidiaAccepted);
        Assert.Equal("nothing", window.Heard);
        host.Downloaded(2_000_000, 5_000_000);
        Assert.Equal(("Downloading Helper models: 2 of 5 MB", false), voice.Card);
        Assert.Equal(0.4, voice.DownloadedPart);
        host.FinishDownload();
        Assert.Equal("nothing", window.Heard);
        host.FinishDownload();
        Assert.Null(voice.DownloadedPart);
        Assert.Equal("nothing", window.Heard);
        host.FinishLoad();
        Running(modelA);
        Assert.Empty(window.Notified);
    }

    [Fact]
    public void FailedDownload_StaysMutedAndSaysSo_AndOffAndOnTriesAgain()
    {
        host.Installed.Clear();
        window.Confirm = _ => AiDownloadAnswer.Everything;
        SwitchOn();
        host.FailDownload(new IOException("Not enough disk space."));
        MutedBecause("Download failed: Not enough disk space.");
        Assert.Null(voice.DownloadedPart);
        Assert.Empty(host.Loads);

        voice.SwitchOff();
        SwitchOn();
        // A server that stops answering ends in a cancellation nobody asked for.
        host.FailDownload(new TaskCanceledException());
        MutedBecause("the server stopped answering");

        voice.SwitchOff();
        SwitchOn();
        host.FinishDownload();
        host.FinishDownload();
        host.FinishLoad();
        Running(modelA);
    }

    [Fact]
    public void CancellingTheDialogThatSwitchingOnOpened_SwitchesItOffAgain()
    {
        host.Installed.Clear();
        window.Confirm = _ => AiDownloadAnswer.Cancel;
        SwitchOn();
        Assert.False(settings.AiVoiceEnabled);
        Assert.Equal("real voice", window.Heard);

        settings.AiVoiceModelPath = null;
        window.Choose = () => false;
        SwitchOn();
        Assert.False(settings.AiVoiceEnabled);
        Assert.Equal("real voice", window.Heard);
        Assert.Equal(("Load a voice model first.", false), voice.Card);
        Assert.Empty(window.Notified);
    }

    [Fact]
    public void SwitchingOnWithoutAModel_AsksForOne()
    {
        settings.AiVoiceModelPath = null;
        window.Choose = () =>
        {
            settings.AiVoiceModelPath = modelB;
            return true;
        };
        SwitchOn();
        host.FinishLoad();
        Running(modelB);
    }

    [Fact]
    public void CancellingADialogThatAChangeOpened_NeverLetsTheRealVoiceOut()
    {
        settings.AiVoiceBackend = "Cpu";
        host.Installed.Remove(Nvidia.Folder);
        SwitchOnAndLoad();

        // Only NVIDIA's files are missing: the CPU can go on.
        int asked = 0;
        window.Confirm = _ =>
        {
            asked++;
            return AiDownloadAnswer.Cancel;
        };
        settings.AiVoiceBackend = "Cuda";
        Changed();
        Running(modelA);
        settings.AiVoiceDelay = "Safe";
        Changed();
        host.FinishLoad();
        Running(modelA);
        Assert.Equal(AiBackend.Cpu, host.Loads[^1].Backend);
        Assert.Equal(1, asked); // not at every change

        // Nothing it could run on: muted.
        host.Installed.Clear();
        settings.AiVoiceBackend = "Cpu";
        Changed();
        MutedBecause("not downloaded");
    }

    [Fact]
    public void SkippingNvidiasFiles_DownloadsTheRestAndRunsOnTheCpu()
    {
        host.Installed.Clear();
        window.Confirm = _ => AiDownloadAnswer.WithoutNvidia;
        SwitchOn();
        Assert.False(settings.AiVoiceNvidiaAccepted);
        host.FinishDownload();
        host.FinishLoad();
        Running(modelA);
        Assert.Equal(new[] { Helpers.Folder }, host.Installs);
        Assert.Equal(AiBackend.Cpu, host.Loads[0].Backend);

        // Off and on within the minute the model stays loaded: at once, and no question.
        window.Confirm = _ => throw new InvalidOperationException("asked again");
        voice.SwitchOff();
        SwitchOn();
        Running(modelA);
        Assert.Single(host.Loads);
    }

    [Fact]
    public void WithoutAnNvidiaCard_RunsOnTheCpuAndSaysWhy()
    {
        host.NoGpu = "No NVIDIA graphics driver was found.";
        host.Installed.Remove(Nvidia.Folder);
        SwitchOnAndLoad();
        Assert.Equal(AiBackend.Cpu, host.Loads[0].Backend);
        Assert.Contains("No NVIDIA graphics driver", host.Loads[0].Note);
    }

    [Fact]
    public void ModelThatDoesNotLoad_StaysMutedAndSaysSo()
    {
        SwitchOn();
        host.FinishLoad("fcpe.onnx is not an RVC voice model");
        MutedBecause("AI voice could not start: fcpe.onnx is not an RVC voice model.");

        host.Throws = new OutOfMemoryException("No memory.");
        voice.SwitchOff();
        SwitchOn();
        MutedBecause("No memory.");
    }

    // ---- Changes while busy ------------------------------------------------------------------

    public static TheoryData<string> Changes => new() { "model", "index", "backend", "delay", "quality", "profile" };

    private Load Change(string what)
    {
        var was = host.Loads[^1];
        switch (what)
        {
            case "model":
                settings.AiVoiceModelPath = modelB;
                Changed();
                return was with { Model = modelB };
            case "index":
                settings.AiVoiceIndexPath = NewFile("b", "chosen.index");
                Changed();
                return was with { Index = settings.AiVoiceIndexPath };
            case "backend":
                settings.AiVoiceBackend = "Cpu";
                Changed();
                return was with { Backend = AiBackend.Cpu };
            case "delay":
                settings.AiVoiceDelay = "Safe";
                Changed();
                return was with { Delay = AiVoiceDelay.Safe };
            case "quality":
                settings.AiVoiceQuality = "Best";
                Changed();
                return was with { Quality = AiVoiceQuality.Best };
            default:
                Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelB });
                return was with { Model = modelB };
        }
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public void ChangeWhileLoading_IsLoadedNext_AndOnlyThenHeard(string what)
    {
        SwitchOn();
        var wanted = Change(what);
        Assert.Single(host.Loads);
        host.FinishLoad();
        Assert.Equal("nothing", window.Heard); // not the voice the window no longer shows
        Assert.Equal(wanted, host.Loads[1]);
        host.FinishLoad();
        Running(wanted.Model);
        Assert.Equal(2, host.Loads.Count);
        Assert.Empty(window.Notified);
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public void ChangeWhileRunning_Loads(string what)
    {
        SwitchOnAndLoad();
        var wanted = Change(what);
        Assert.Equal("nothing", window.Heard);
        host.FinishLoad();
        Assert.Equal(wanted, host.Loads[1]);
        Running(wanted.Model);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("delay")]
    [InlineData("quality")]
    [InlineData("profile")]
    public void ChangeWhileDownloading_IsWhatGetsLoaded(string what)
    {
        SwitchOnAndLoad(); // gives Change something to start from
        voice.SwitchOff();
        host.Installed.Clear();
        window.Confirm = _ => AiDownloadAnswer.Everything;
        SwitchOn();
        var wanted = Change(what);
        window.Confirm = _ => throw new InvalidOperationException("asked again");
        host.FinishDownload();
        host.FinishDownload();
        Assert.Equal(wanted, host.Loads[1]);
        host.FinishLoad();
        Running(wanted.Model);
        Assert.Equal(2, host.Loads.Count);
    }

    [Fact]
    public void ChangedAndChangedBackWhileLoading_LoadsOnce()
    {
        SwitchOn();
        settings.AiVoiceDelay = "Safe";
        Changed();
        settings.AiVoiceDelay = "Normal";
        Changed();
        host.FinishLoad();
        Running(modelA);
        Assert.Single(host.Loads);
    }

    [Fact]
    public void FailureOfAModelThatWasReplacedWhileLoading_IsNotReported()
    {
        SwitchOn();
        settings.AiVoiceModelPath = modelB;
        Changed();
        host.FinishLoad("broken");
        host.FinishLoad();
        Running(modelB);
        Assert.Empty(window.Notified);
    }

    [Fact]
    public void ChoosingTheCpuWhileNvidiasFilesDownload_StopsThatDownload()
    {
        host.Installed.Clear();
        window.Confirm = _ => AiDownloadAnswer.Everything;
        SwitchOn();
        settings.AiVoiceBackend = "Cpu";
        Changed();
        Assert.True(host.Installing); // the helper models are needed either way
        host.FinishDownload();
        Assert.Equal(new[] { Helpers.Folder }, host.Installs);
        Assert.Equal(AiBackend.Cpu, host.Loads[0].Backend);
        host.FinishLoad();
        Running(modelA);

        settings.AiVoiceBackend = "Cuda";
        Changed();
        Assert.True(host.Installing);
        Assert.Equal("AI voice", window.Heard); // the CPU goes on meanwhile
        settings.AiVoiceBackend = "Cpu";
        Changed();
        Assert.False(host.Installing);
        Running(modelA);
        Assert.Single(host.Loads);
    }

    [Fact]
    public void SwitchedOffWhileLoading_StaysOff()
    {
        SwitchOn();
        settings.AiVoiceModelPath = modelB;
        Changed();
        voice.SwitchOff();
        Assert.Equal("real voice", window.Heard);
        host.FinishLoad();
        Assert.False(settings.AiVoiceEnabled);
        Assert.Equal("real voice", window.Heard);
        Assert.Single(host.Loads); // nobody would hear B
        Assert.Empty(window.Notified);

        Check(voice.UnloadIfOffAsync());
        Assert.Equal(1, host.Unloads);
        SwitchOn();
        host.FinishLoad();
        Running(modelB);
    }

    [Fact]
    public void SwitchedOffAndOnWhileLoading_KeepsTheLoad()
    {
        SwitchOn();
        voice.SwitchOff();
        SwitchOn();
        Assert.Equal("nothing", window.Heard);
        host.FinishLoad();
        Running(modelA);
        Assert.Single(host.Loads);
    }

    [Fact]
    public void SwitchedOffWhileDownloading_StopsTheDownload()
    {
        host.Installed.Clear();
        window.Confirm = _ => AiDownloadAnswer.Everything;
        SwitchOn();
        voice.SwitchOff();
        Assert.False(host.Installing);
        Assert.False(settings.AiVoiceEnabled);
        Assert.Equal("real voice", window.Heard);
        Assert.Contains("Download stopped", voice.Card.Text);
        Assert.Empty(host.Loads);
        Assert.Empty(window.Notified);
    }

    [Fact]
    public void SwitchedOffWhileADialogIsOpen_Wins()
    {
        host.Installed.Clear();
        window.Confirm = _ =>
        {
            Apply(new Profile { AiVoiceEnabled = false }); // from the tray menu
            return AiDownloadAnswer.Everything;
        };
        SwitchOn();
        Assert.False(settings.AiVoiceEnabled);
        Assert.Equal("real voice", window.Heard);
        Assert.Empty(host.Installs);
    }

    // ---- The model fails while running ----------------------------------------------------------

    [Fact]
    public void Fault_IsReportedAndReloadedOnce_ThenStaysMuted()
    {
        SwitchOnAndLoad();
        host.Fail("CUDA out of memory");
        Assert.Contains("CUDA out of memory", Assert.Single(window.Notified));
        Assert.Equal("nothing", window.Heard);
        Assert.Equal(2, host.Loads.Count);
        Assert.Equal(host.Loads[0], host.Loads[1]);
        host.FinishLoad();
        Running(modelA);

        time += TimeSpan.FromSeconds(30);
        host.Fail("CUDA out of memory");
        MutedBecause("stopped again: CUDA out of memory");
        Assert.Equal(2, window.Notified.Count);
        Assert.Equal(2, host.Loads.Count);
        Assert.Equal(1, host.Unloads); // its GPU memory is free again

        // Off and on is a real reload, and starts with a clean slate.
        voice.SwitchOff();
        Assert.Equal("real voice", window.Heard);
        SwitchOn();
        Assert.Equal(3, host.Loads.Count);
        host.FinishLoad();
        Running(modelA);
        host.Fail("CUDA out of memory");
        Assert.Equal(4, host.Loads.Count);
    }

    [Fact]
    public void FaultLongAfterAReload_IsReloadedAgain()
    {
        SwitchOnAndLoad();
        host.Fail("driver reset");
        host.FinishLoad();
        time += AiVoiceController.SoonAfterReload + TimeSpan.FromSeconds(1);
        host.Fail("driver reset");
        host.FinishLoad();
        Running(modelA);
        Assert.Equal(3, host.Loads.Count);
        Assert.Equal(2, window.Notified.Count);
    }

    [Fact]
    public void ReloadAfterAFaultThatFails_StaysMuted()
    {
        SwitchOnAndLoad();
        host.Fail("driver reset");
        host.FinishLoad("no CUDA device");
        MutedBecause("could not start: no CUDA device.");
        Assert.Equal(2, host.Loads.Count);
    }

    [Fact]
    public void FaultWhileOff_IsNotReported_AndSwitchingOnReloads()
    {
        SwitchOnAndLoad();
        voice.SwitchOff();
        host.Fail("out of memory"); // the last block was still being converted
        Assert.Empty(window.Notified);
        Assert.Single(host.Loads);
        SwitchOn();
        Assert.Equal(2, host.Loads.Count);
        host.FinishLoad();
        Running(modelA);
        Assert.Empty(window.Notified); // it was the user who asked for this load
    }

    [Fact]
    public void SwitchedOffWhileReloadingAfterAFault_StaysOff()
    {
        SwitchOnAndLoad();
        host.Fail("driver reset");
        voice.SwitchOff();
        host.FinishLoad();
        Assert.Equal("real voice", window.Heard);
        SwitchOn();
        Running(modelA);
        Assert.Equal(2, host.Loads.Count);
    }

    [Fact]
    public void FaultWhileDownloadingForAnotherSetting_IsReportedAtOnce()
    {
        settings.AiVoiceBackend = "Cpu";
        host.Installed.Remove(Nvidia.Folder);
        SwitchOnAndLoad();
        window.Confirm = _ => AiDownloadAnswer.Everything;
        settings.AiVoiceBackend = "Cuda";
        Changed();
        host.Fail("out of memory");
        Assert.Contains("out of memory", Assert.Single(window.Notified));
        Assert.Equal("nothing", window.Heard);
        host.FinishDownload();
        host.FinishLoad();
        Running(modelA);
        Assert.Equal(AiBackend.Cuda, host.Loads[^1].Backend);
    }

    // ---- Profiles ----------------------------------------------------------------------------------

    [Fact]
    public void ProfileNeverUsesAnotherVoicesIndex()
    {
        string chosen = NewFile("a", "training-run-3.index");
        NewFile("a", "other.index"); // two in the folder: MicFX cannot tell which one is A's
        settings.AiVoiceIndexPath = chosen;
        SwitchOnAndLoad();
        Assert.Equal(chosen, host.Loads[^1].Index);

        // An older profile does not say which index B uses: not A's.
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelB });
        host.FinishLoad();
        Running(modelB);
        Assert.Null(settings.AiVoiceIndexPath);
        Assert.Null(host.Loads[^1].Index);

        // One saved now does.
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelA, AiVoiceIndexPath = chosen });
        host.FinishLoad();
        Running(modelA);
        Assert.Equal(chosen, host.Loads[^1].Index);

        // "" is "the one next to the model".
        string own = NewFile("b", "B.index");
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelB, AiVoiceIndexPath = "" });
        host.FinishLoad();
        Running(modelB);
        Assert.Equal(own, host.Loads[^1].Index);
    }

    [Fact]
    public void OldProfileWithTheSameModel_KeepsTheChosenIndex()
    {
        settings.AiVoiceIndexPath = NewFile("b", "chosen.index");
        SwitchOnAndLoad();
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelA });
        Apply(new Profile { AiVoiceEnabled = true }); // no model of its own
        Apply(new Profile());                         // from before the AI voice
        Running(modelA);
        Assert.Single(host.Loads);
        Assert.NotNull(settings.AiVoiceIndexPath);
    }

    [Fact]
    public void ProfileSwitchesTheVoiceOnAndOff()
    {
        voice.BeforeEngineStart();
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelB });
        Assert.Equal("nothing", window.Heard);
        host.FinishLoad();
        Running(modelB);
        Apply(new Profile { AiVoiceEnabled = false, AiVoiceModelPath = modelA });
        Assert.False(settings.AiVoiceEnabled);
        Assert.Equal("real voice", window.Heard);
        Assert.Single(host.Loads);
        SwitchOn();
        host.FinishLoad();
        Running(modelA);
    }

    [Fact]
    public void ProfileWithAMissingModel_StaysMuted_AndTheWayBackIsInstant()
    {
        SwitchOnAndLoad();
        Apply(new Profile { Name = "Robot", AiVoiceEnabled = true, AiVoiceModelPath = Path.Combine(root, "robot.onnx") });
        MutedBecause("robot.onnx");
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelA });
        Running(modelA);
        Assert.Single(host.Loads);
    }

    [Fact]
    public void ProfileChosenInTheTrayMenu_OpensNoDialogs()
    {
        host.Installed.Clear();
        voice.BeforeEngineStart();
        Apply(new Profile { AiVoiceEnabled = true, AiVoiceModelPath = modelB }, canAsk: false);
        MutedBecause("not downloaded");
    }

    // ---- Unloading ------------------------------------------------------------------------------------

    [Fact]
    public void Unload_OnlyHappensWhileOff()
    {
        SwitchOnAndLoad();
        Check(voice.UnloadIfOffAsync());
        Assert.Equal(0, host.Unloads);
        Running(modelA);
        voice.SwitchOff();
        Check(voice.UnloadIfOffAsync());
        Assert.Equal(1, host.Unloads);
        SwitchOn();
        host.FinishLoad();
        Running(modelA);
        Assert.Equal(2, host.Loads.Count);
    }

    [Fact]
    public void PitchAndIndexRate_ReachTheHostBeforeItLoads()
    {
        settings.AiVoicePitch = 7;
        settings.AiVoiceIndexRate = 0.3f;
        SwitchOn();
        Assert.Equal(7f, host.Pitch);
        Assert.Equal(0.3f, host.IndexRate);
    }
}
