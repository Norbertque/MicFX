using System.Collections.Concurrent;
using System.Diagnostics;
using MicFX.Audio;
using MicFX.DeviceProbe;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
{
    Console.WriteLine("This stops Windows services and changes audio devices: only for the temporary machines of GitHub Actions.");
    return 2;
}

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {what}");
    if (!ok) failures++;
}

switch (args[0])
{
    case "install": Machine.InstallDevice(args[1], args[2]); break;
    case "rename": Rename(args[1]); break;
    case "list": List(); break;
    case "compare": Compare(); break;
    case "engine": Engine(args[1]); break;
    case "notify": Notify(); break;
    case "crash": Crash(args[1], expected: args[2] == "crashes"); break;
    case "victim": Victim(args[1]); break;
    case "app": failures += AppRun.Run(args[1], expectCrash: args[2] == "crashes"); break;
    default: throw new ArgumentException(args[0]);
}
return failures;

// ---------- devices ----------

MMDevice Mic() => First(DataFlow.Capture);
MMDevice Speaker() => First(DataFlow.Render);

MMDevice First(DataFlow flow)
{
    var devices = new MMDeviceEnumerator().EnumerateAudioEndPoints(flow, DeviceState.Active);
    return devices.Count > 0 ? devices[0] : throw new InvalidOperationException($"no {flow} device");
}

void List()
{
    foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
    {
        var devices = new MMDeviceEnumerator().EnumerateAudioEndPoints(flow, DeviceState.All);
        foreach (var device in devices)
            Console.WriteLine($"{flow}: {device.FriendlyName}  {device.State}  {device.ID}" +
                (device.State == DeviceState.Active ? $"  {device.AudioClient.MixFormat}" : ""));
        Check(devices.Any(d => d.State == DeviceState.Active), $"an active {flow} device");
    }
}

// MicFX refuses to record from the cable it plays into, which it recognises by
// the name. Here the cable is the only device there is.
void Rename(string name)
{
    foreach (var device in new[] { Mic(), Speaker() })
    {
        Machine.RenameAdapter(device, name);
        Console.WriteLine($"{device.DataFlow}: {First(device.DataFlow).FriendlyName}");
    }
    Check(!AudioDevices.IsVirtualCableLoop(Mic().FriendlyName, Speaker().FriendlyName), "not recognised as a cable any more");
}

// ---------- the old and the new capture, side by side ----------

void Compare()
{
    var mic = Mic();
    var streams = new[]
    {
        new Recording("NAudio 20 ms", new WasapiCapture(mic, true, 20)),
        new Recording("new    20 ms", new SharedCapture(mic, 20)),
        new Recording("NAudio 10 ms", new WasapiCapture(mic, true, 10)),
        new Recording("new    10 ms", new SharedCapture(mic, 10)),
        new Recording("NAudio polled", new WasapiCapture(mic, false, 500)),
        new Recording("new    polled", new SharedCapture(mic, 500, polled: true)),
    };
    foreach (var stream in streams) stream.Start();
    using (Machine.Play(Speaker(), new SignalGenerator(48000, 2) { Type = SignalGeneratorType.White, Gain = 0.25 }))
        Thread.Sleep(10_000);
    foreach (var stream in streams) stream.Stop();

    for (int i = 0; i < streams.Length; i += 2)
    {
        var (old, own) = (streams[i], streams[i + 1]);
        Check(old.Format.Equals(own.Format), $"{own.Name}: same format ({own.Format})");
        var (same, compared, laterMs) = old.CompareWith(own);
        Check(compared > 8 * 48000 && same == compared, $"{own.Name}: {same} of {compared} frames are identical to {old.Name}");
        Check(Math.Abs(laterMs) < 3, $"{own.Name}: arrives {laterMs:+0.00;-0.00} ms later; {own.Packets} packets, {old.Packets} before");
        Check(own.Error == null, $"{own.Name}: ended without an error ({own.Error?.Message})");
        Console.WriteLine($"      {own.Name}: Stop took {own.StopMs} ms, {old.StopMs} ms before");
    }
}

// ---------- the crash ----------

void Victim(string which)
{
    IWaveIn capture = which switch
    {
        "naudio" => new WasapiCapture(Mic(), true, 20),
        "naudio-polled" => new WasapiCapture(Mic(), false, 500),
        "new" => new SharedCapture(Mic(), 20),
        "new-polled" => new SharedCapture(Mic(), 500, polled: true),
        "exclusive" => new ExclusiveCapture(Mic(), new WaveFormat(48000, 16, 2), 10),
        _ => throw new ArgumentException(which)
    };
    capture.RecordingStopped += (_, e) => Console.WriteLine($"stopped: {(e.Exception == null ? "no error" : AudioDevices.Describe(e.Exception))}");
    capture.StartRecording();
    Console.WriteLine("recording");
    Console.In.ReadLine();
    capture.Dispose();
    Console.WriteLine("survived");
}

void Crash(string which, bool expected)
{
    Machine.StartAudio();
    using var victim = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"victim {which}")
    {
        RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
    })!;
    var lines = new ConcurrentQueue<string>();
    victim.OutputDataReceived += (_, e) => { if (e.Data != null) lines.Enqueue(e.Data); };
    victim.ErrorDataReceived += (_, e) => { if (e.Data != null) lines.Enqueue(e.Data); };
    victim.BeginOutputReadLine();
    victim.BeginErrorReadLine();
    bool recording = SpinWait.SpinUntil(() => lines.Contains("recording") || victim.HasExited, 15_000) && !victim.HasExited;
    Check(recording, $"{which} is recording");
    if (recording)
    {
        Thread.Sleep(1000);
        Machine.StopAudio();
        bool crashed = victim.WaitForExit(10_000);
        Check(crashed == expected, $"{which}: the process {(crashed ? $"crashed (0x{victim.ExitCode:X8})" : "is still running")}");
        if (!crashed)
        {
            victim.StandardInput.WriteLine();
            Check(victim.WaitForExit(10_000) && victim.ExitCode == 0, $"{which}: closes normally afterwards");
            victim.WaitForExit();
            Check(lines.Any(l => l.StartsWith("stopped: ") && l != "stopped: no error"), $"{which}: reported the error");
        }
    }
    foreach (var line in lines) Console.WriteLine("      | " + line);
    Machine.StartAudio();
}

// ---------- the whole engine ----------

void Engine(string latency)
{
    var engine = new AudioEngine();
    engine.SetLatencyMode(latency);
    engine.SetMasterVolume(0.1f); // the output comes back in through the cable: keep that from building up
    float input = -100, output = -100;
    engine.LevelsAvailable += r => { input = r.InputDb; output = r.OutputDb; };
    Exception? captureError = null, outputError = null;
    engine.CaptureFailed += ex => captureError = ex;
    engine.OutputFailed += ex => outputError = ex;

    void HearsTheTone(string when)
    {
        using (Machine.Play(Speaker(), new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.25 }))
        {
            Thread.Sleep(3000);
            var flow = engine.CaptureFlow;
            Check(input is > -16 and < -8, $"{when}: input {input:0.0} dB, output {output:0.0} dB (a tone of -12 dB is playing)");
            Check(flow is { Rate: > 0.95 and < 1.05 }, $"{when}: the mic delivers {flow?.Rate:0.000} of its rate, exclusive: {flow?.Exclusive}");
        }
    }

    engine.Start(Mic(), Speaker());
    Console.WriteLine($"      {latency}: {engine.CaptureNote ?? "shared"}, {engine.EstimatedLatencyMs} ms");
    if (latency == "Lowest") Check(engine.CaptureFlow?.Exclusive == true, "exclusive mode opened");
    HearsTheTone("before");

    Machine.StopAudio();
    SpinWait.SpinUntil(() => captureError != null && outputError != null, 10_000);
    Check(captureError != null && engine.CaptureLost, $"the mic's failure is reported: {(captureError == null ? "no" : AudioDevices.Describe(captureError))}");
    Check(outputError != null && engine.OutputLost, $"the output's failure is reported: {(outputError == null ? "no" : AudioDevices.Describe(outputError))}");
    try
    {
        engine.Start(Mic(), Speaker());
        Check(false, "starting without the service should fail");
    }
    catch (Exception ex)
    {
        engine.Stop();
        Check(true, $"starting without the service fails with: {AudioDevices.Describe(ex)} ({ex.GetType().Name} 0x{ex.HResult:X8})");
    }

    Machine.StartAudio();
    engine.Start(Mic(), Speaker());
    HearsTheTone("after");

    // The other way round: something MicFX plays has to come out at the far end.
    engine.SetMicGain(0);
    engine.SetMasterVolume(0.5f);
    string clip = Path.Combine(Path.GetTempPath(), "micfx-probe.wav");
    WaveFileWriter.CreateWaveFile16(clip, new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 880, Gain = 0.5 }.Take(TimeSpan.FromSeconds(4)));
    using (var far = new SharedCapture(Mic(), 20))
    {
        float peak = 0;
        far.DataAvailable += (_, e) =>
        {
            for (int i = 0; i + 4 <= e.BytesRecorded; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(e.Buffer, i)));
        };
        far.StartRecording();
        engine.PlayClip(clip, 1, loop: false);
        Thread.Sleep(2000);
        Check(peak is > 0.05f and < 0.5f, $"a clip comes out at the far end with a peak of {peak:0.000}");
    }
    engine.Stop();
}

// ---------- device notifications ----------

void Notify()
{
    int first = 0;
    using var watcher = new DeviceWatcher();
    watcher.Changed += () => Interlocked.Increment(ref first);

    void Replug(string when)
    {
        int second = 0;
        using var fresh = new DeviceWatcher();
        fresh.Changed += () => Interlocked.Increment(ref second);
        Interlocked.Exchange(ref first, 0);
        Machine.Replug();
        Console.WriteLine($"      {when}: {first} notifications, {second} for a new registration");
        Check(second > 0, $"{when}: unplugging is reported to a new registration");
        Check(first > 0, $"{when}: unplugging is reported to the first registration");
    }

    Replug("at first");
    Machine.StopAudio();
    Machine.StartAudio();
    Replug("after the audio service has restarted");
    Machine.StopAudio(endpointsToo: true);
    Machine.StartAudio();
    Replug("after both services have restarted");
}
