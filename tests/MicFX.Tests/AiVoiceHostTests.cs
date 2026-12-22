using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using MicFX.AiVoice;
using MicFX.Audio;
using MicFX.Models;
using Xunit;

namespace MicFX.Tests;

/// <summary>The host's life cycle with the tiny test models on the CPU.</summary>
public class AiVoiceHostTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private readonly string root = Path.Combine(Path.GetTempPath(), "micfx-host-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    private sealed class Server : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Files.TryGetValue(request.RequestUri!.ToString(), out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private AiVoiceHost Host()
    {
        var server = new Server();
        PinnedFile Serve(string name, string fixture)
        {
            var data = File.ReadAllBytes(Path.Combine(Fixtures, fixture));
            string url = "https://example.test/" + name;
            server.Files[url] = data;
            return new PinnedFile(name, url, data.Length, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant());
        }
        var helpers = new FileSet("models-test", "Helper models", new[] { Serve("contentvec.onnx", "contentvec-tiny.onnx"), Serve("fcpe.onnx", "fcpe-tiny.onnx") });
        var cuda = new FileSet("cuda-test", "NVIDIA libraries", new[] { Serve("cudart.dll", "gen-webui.onnx") });
        return new AiVoiceHost(new AiVoiceHostOptions { Root = root, Helpers = helpers, Cuda = cuda, ManageNativeRuntime = false, Http = server });
    }

    [Fact]
    public async Task DownloadsLoadsRunsAndUnloads()
    {
        using var host = Host();
        int changes = 0;
        host.Changed += () => Interlocked.Increment(ref changes);

        var missing = host.MissingFiles(AiBackend.Cpu);
        Assert.Single(missing);
        await host.InstallAsync(missing, null, CancellationToken.None);
        Assert.Empty(host.MissingFiles(AiBackend.Cpu));
        Assert.Single(host.MissingFiles(AiBackend.Cuda));

        host.Pitch = 5;
        Assert.True(await host.LoadAsync(Path.Combine(Fixtures, "gen-micfx.onnx"), AiBackend.Cpu, AiVoiceDelay.Normal));
        Assert.Equal(AiVoiceState.Running, host.State);
        Assert.NotNull(host.Stream);
        Assert.Equal(AiBackend.Cpu, host.Backend);
        Assert.Equal(210, host.DelayMs);
        Assert.Contains("ms per block after warm-up", File.ReadAllText(host.Log.Path!));

        var stream = host.Stream!;
        await host.UnloadAsync();
        Assert.Null(host.Stream);
        Assert.Equal(AiVoiceState.Off, host.State);
        Assert.True(stream.WorkerExited.IsCompleted);
        Assert.True(changes >= 4);
    }

    [Fact]
    public async Task GpuWithoutNvidiaLibraries_RunsOnTheCpuAndSaysSo()
    {
        using var host = Host();
        await host.InstallAsync(host.MissingFiles(AiBackend.Cpu), null, CancellationToken.None);
        Assert.True(await host.LoadAsync(Path.Combine(Fixtures, "gen-micfx.onnx"), AiBackend.Cuda, AiVoiceDelay.Safe));
        Assert.Equal(AiBackend.Cpu, host.Backend);
        Assert.Contains("Running on the CPU", host.Status);
        await host.UnloadAsync();
    }

    [Fact]
    public async Task HigherQualityAndAnIndex_StepDownOrAreDroppedWithANote_NeverFail()
    {
        using var host = Host();
        await host.InstallAsync(host.MissingFiles(AiBackend.Cpu), null, CancellationToken.None);
        // The test index has 16 features per frame, the test model 768: reported, voice still runs.
        // The test model has 64 frames, too few for Best: it steps down to High and says so.
        string index = Path.Combine(Fixtures, "ivf-full.index");
        Assert.True(await host.LoadAsync(Path.Combine(Fixtures, "gen-micfx.onnx"), AiBackend.Cpu, AiVoiceDelay.Normal,
            quality: AiVoiceQuality.Best, indexPath: index));
        Assert.Equal(AiVoiceDelays.Ms(AiVoiceDelay.Normal, AiVoiceQuality.High), host.DelayMs);
        Assert.Null(host.IndexPath);
        Assert.Contains("Index not used", host.Status);
        Assert.Contains("using High", host.Status);
        await host.UnloadAsync();
    }

    [Fact]
    public void IndexFile_IsFoundNextToTheModel()
    {
        Directory.CreateDirectory(root);
        string model = Path.Combine(root, "Voice.onnx");
        File.WriteAllText(model, "");
        Assert.Null(AiVoiceHost.FindIndex(model));
        string only = Path.Combine(root, "model.index");
        File.WriteAllText(only, "");
        Assert.Equal(only, AiVoiceHost.FindIndex(model));             // the only one in the folder
        string named = Path.Combine(root, "Voice.index");
        File.WriteAllText(named, "");
        Assert.Equal(named, AiVoiceHost.FindIndex(model));            // the model's own name wins
        Assert.Equal(only, AiVoiceHost.FindIndex(model, only));       // a chosen one wins over both
        Assert.Equal(named, AiVoiceHost.FindIndex(model, Path.Combine(root, "gone.index")));
    }

    [Fact]
    public async Task NotAVoiceModel_FailsWithAReason()
    {
        using var host = Host();
        await host.InstallAsync(host.MissingFiles(AiBackend.Cpu), null, CancellationToken.None);
        Assert.False(await host.LoadAsync(Path.Combine(Fixtures, "fcpe-tiny.onnx"), AiBackend.Cpu, AiVoiceDelay.Normal));
        Assert.Equal(AiVoiceState.Failed, host.State);
        Assert.Contains("not an RVC voice model", host.Status);
        Assert.Null(host.Stream);
    }

    [Fact]
    public async Task MissingDownloads_AreReportedNotGuessed()
    {
        using var host = Host();
        Assert.False(await host.LoadAsync(Path.Combine(Fixtures, "gen-micfx.onnx"), AiBackend.Cpu, AiVoiceDelay.Normal));
        Assert.Contains("not downloaded", host.Status);
    }

    [Fact]
    public async Task ModelThatFailsWhileRunning_IsReported_AndLoadingAgainBringsItBack()
    {
        using var host = Host();
        await host.InstallAsync(host.MissingFiles(AiBackend.Cpu), null, CancellationToken.None);
        string model = Path.Combine(Fixtures, "gen-micfx.onnx");
        Assert.True(await host.LoadAsync(model, AiBackend.Cpu, AiVoiceDelay.Normal));
        Assert.Null(host.Fault);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Changed += () => { if (host.Fault != null) reported.TrySetResult(); };

        BreakModel(host);
        var failed = host.Stream!;
        await SpeakUntil(failed, () => reported.Task.IsCompleted);
        Assert.NotNull(host.Fault);
        Assert.DoesNotContain('\n', host.Fault);
        Assert.Contains("The model stopped", File.ReadAllText(host.Log.Path!));

        Assert.True(await host.LoadAsync(model, AiBackend.Cpu, AiVoiceDelay.Normal));
        Assert.Null(host.Fault);
        Assert.NotSame(failed, host.Stream);
        await SpeakUntil(host.Stream!, () => host.Stream!.LastComputeMs > 0);
        Assert.Null(host.Fault);
        await host.UnloadAsync();
        Assert.Null(host.Fault);
    }

    /// <summary>Makes ONNX Runtime itself refuse the next call.</summary>
    private static void BreakModel(AiVoiceHost host)
    {
        object loaded = typeof(AiVoiceHost).GetField("current", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
        ((OnnxVoiceGenerator)loaded.GetType().GetProperty("Generator")!.GetValue(loaded)!).Cancel();
    }

    /// <summary>
    /// The window's part and the UI thread, without WPF: posted work waits in a queue
    /// until the test runs it, and the audio stage is read in between.
    /// </summary>
    private sealed class Desk : SynchronizationContext, IAiVoiceWindow
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> queue = new();
        private readonly AppSettings settings;
        private readonly Random rng = new(1);
        private readonly float[] mic = new float[480];
        private readonly float[] sent = new float[480];
        public readonly AiVoiceSampleProvider Stage;
        public readonly List<string> Notified = new();
        public bool ConvertedVoiceHeard;

        public Desk(AppSettings settings)
        {
            this.settings = settings;
            Stage = new AiVoiceSampleProvider(new MicSource(this));
        }

        private sealed class MicSource(Desk desk) : NAudio.Wave.ISampleProvider
        {
            public NAudio.Wave.WaveFormat WaveFormat { get; } = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
            public int Read(float[] buffer, int offset, int count)
            {
                Array.Copy(desk.mic, 0, buffer, offset, count);
                return count;
            }
        }

        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue(() => d(state));
        public void Post(Action action) => queue.Enqueue(action);
        public void Play(bool on, VoiceStream? stream) { Stage.Stream = stream; Stage.Enabled = on; }
        public bool ChooseModel() => throw new InvalidOperationException("asked for a model");
        public AiDownloadAnswer ConfirmDownloads(IReadOnlyList<FileSet> missing) => AiDownloadAnswer.Everything;
        public void Notify(string problem) => Notified.Add(problem);
        public void Refresh() { }

        /// <summary>Speaks into the mic until the condition holds. While the setting is on, none of it may come out unconverted.</summary>
        public void SpeakUntil(Func<bool> done)
        {
            ConvertedVoiceHeard = false;
            var before = Current;
            SetSynchronizationContext(this);
            try
            {
                for (int k = 0; k < 4000 && !done(); k++)
                {
                    while (queue.TryDequeue(out var action)) action();
                    for (int i = 0; i < mic.Length; i++) mic[i] = 0.3f * (float)(rng.NextDouble() * 2 - 1);
                    Stage.Read(sent, 0, sent.Length);
                    double through = 0, energy = 0, power = 0;
                    for (int i = 0; i < mic.Length; i++)
                    {
                        through += sent[i] * mic[i];
                        energy += mic[i] * mic[i];
                        power += sent[i] * sent[i];
                    }
                    ConvertedVoiceHeard = power > 0;
                    if (settings.AiVoiceEnabled)
                        Assert.True(power == 0 || Math.Abs(through) / Math.Sqrt(energy * power) < 0.5, "the real voice went out");
                    Thread.Sleep(3);
                }
            }
            finally
            {
                SetSynchronizationContext(before);
            }
            Assert.True(done());
        }
    }

    [Fact]
    public void WithTheRealHostAndAudioStage_TheRealVoiceNeverGoesOut_WhateverFails()
    {
        using var host = Host();
        var settings = new AppSettings { AiVoiceEnabled = true, AiVoiceBackend = "Cpu", AiVoiceModelPath = Path.Combine(Fixtures, "gen-micfx.onnx") };
        var desk = new Desk(settings);
        var voice = new AiVoiceController(settings, desk, () => host);

        // Start-up without the downloads; the engine runs a moment before the window gets to the AI voice.
        voice.BeforeEngineStart();
        int reads = 0;
        desk.SpeakUntil(() => ++reads > 10);
        desk.Post(() => _ = voice.ResumeAsync());
        desk.SpeakUntil(() => voice.Problem != null);
        Assert.Contains("not downloaded", Assert.Single(desk.Notified));

        // Off and on: downloads, loads, speaks.
        desk.Post(() => { voice.SwitchOff(); _ = voice.SwitchOnAsync(); });
        desk.SpeakUntil(() => desk.ConvertedVoiceHeard);
        Assert.Null(voice.Problem);

        // The model fails: reloaded on its own.
        var failed = host.Stream;
        BreakModel(host);
        desk.SpeakUntil(() => host.Stream != null && host.Stream != failed && desk.ConvertedVoiceHeard);
        Assert.Equal(2, desk.Notified.Count);
        Assert.Contains("loaded again", desk.Notified[1]);

        // Again right after: muted, with the reason.
        BreakModel(host);
        desk.SpeakUntil(() => voice.Problem != null && host.State == AiVoiceState.Off);
        Assert.Contains("stopped again", voice.Problem);

        // Off and on, and a change while that loads.
        desk.Post(() =>
        {
            voice.SwitchOff();
            _ = voice.SwitchOnAsync();
            settings.AiVoiceDelay = "Safe";
            _ = voice.ChangedAsync();
        });
        desk.SpeakUntil(() => desk.ConvertedVoiceHeard);
        Assert.Equal(AiVoiceDelays.Ms(AiVoiceDelay.Safe), host.DelayMs);

        desk.Post(voice.SwitchOff);
        desk.SpeakUntil(() => !settings.AiVoiceEnabled);
    }

    /// <summary>Plays noise into the stream, about as fast as a mic would, until the condition holds.</summary>
    private static async Task SpeakUntil(VoiceStream stream, Func<bool> done)
    {
        var rng = new Random(1);
        var input = new float[480];
        var output = new float[480];
        stream.BeginGeneration();
        for (int k = 0; k < 2000 && !done(); k++)
        {
            for (int i = 0; i < input.Length; i++) input[i] = 0.3f * (float)(rng.NextDouble() * 2 - 1);
            stream.Process(input, output);
            await Task.Delay(5);
        }
        Assert.True(done());
    }

    [Fact]
    public void DelayPresets_AreOnTheTenMillisecondGrid()
    {
        Assert.Equal(240, AiVoiceDelays.Ms(AiVoiceDelay.Normal, AiVoiceQuality.High));
        Assert.Equal(270, AiVoiceDelays.Ms(AiVoiceDelay.Normal, AiVoiceQuality.Best));
        Assert.Equal(150, AiVoiceDelays.Ms(AiVoiceDelay.Short));
        Assert.Equal(210, AiVoiceDelays.Ms(AiVoiceDelay.Normal));
        Assert.Equal(310, AiVoiceDelays.Ms(AiVoiceDelay.Safe));
        foreach (var d in Enum.GetValues<AiVoiceDelay>())
            foreach (var q in Enum.GetValues<AiVoiceQuality>())
            {
                var t = AiVoiceDelays.Timing(d, q);
                Assert.Equal(0, t.Output % 480);
                Assert.Equal(0, t.Block % 480);
                Assert.Equal(AiVoiceDelays.Quality(q).LookaheadFrames * 480, t.Lookahead);
            }
    }
}

/// <summary>
/// Downloads the real pinned ONNX Runtime and NVIDIA libraries and checks that every
/// one of them, and the CUDA provider, loads by full path. Needs Windows but no GPU,
/// so it runs on the release workflow's runner when MICFX_CUDA_PROBE=1.
/// </summary>
public class CudaLibraryProbe
{
    [Fact]
    public async Task PinnedNvidiaLibraries_Load()
    {
        if (Environment.GetEnvironmentVariable("MICFX_CUDA_PROBE") != "1" || !OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "micfx-cuda-probe");
        var downloader = new PinnedDownloader(root);
        await downloader.InstallAsync(AiVoiceFiles.Runtime, null, CancellationToken.None);
        await downloader.InstallAsync(AiVoiceFiles.Cuda, null, CancellationToken.None);

        Assert.Null(OrtNative.LoadCudaLibraries(downloader.FolderOf(AiVoiceFiles.Cuda)));
        string runtime = downloader.FolderOf(AiVoiceFiles.Runtime);
        System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(runtime, "onnxruntime_providers_shared.dll"));
        // Without an NVIDIA driver the CUDA provider's start-up code fails (0x8007045A,
        // "initialization routine failed"); that still proves every library it imports
        // was found. A missing one would be 0x8007007E ("module not found").
        try
        {
            System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(runtime, "onnxruntime_providers_cuda.dll"));
        }
        catch (DllNotFoundException ex) when (OrtNative.CheckDriver() != null)
        {
            Assert.DoesNotContain("0x8007007E", ex.Message);
            Assert.Contains("0x8007045A", ex.Message);
        }
    }
}
