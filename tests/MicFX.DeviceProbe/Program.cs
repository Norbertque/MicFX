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
    case "list": List(); break;
    case "compare": Compare(); break;
    case "engine": Engine(args[1]); break;
    case "notify": Notify(); break;
    case "crash": Crash(Machine.StopFails); foreach (var cause in Machine.Causes) Crash(cause); break;
    case "victim": Victim(args[1], stopFails: args[2] == Machine.StopFails); break;
    case "mics": failures += MicsRun.Run(args[1], args[2]); break;
    case "app": failures += AppRun.Run(args[1]); break;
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
    Check(!AudioDevices.IsVirtualCableLoop(Mic().FriendlyName, Speaker().FriendlyName), "MicFX does not see a cable's two ends");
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
        // The polled ones look every 250 ms, each by its own clock.
        double limitMs = own.Name.Contains("polled") ? 250 : 3;
        Check(Math.Abs(laterMs) < limitMs, $"{own.Name}: arrives {laterMs:+0.00;-0.00} ms later; {own.Packets} packets, {old.Packets} before");
        Check(own.Error == null, $"{own.Name}: ended without an error ({own.Error?.Message})");
        Console.WriteLine($"      {own.Name}: Stop took {own.StopMs} ms, {old.StopMs} ms before");
    }
}

// ---------- the crash ----------

void Victim(string which, bool stopFails)
{
    if (stopFails) FailingStop.Arm(Mic());
    IWaveIn capture = which switch
    {
        "naudio" => new WasapiCapture(Mic(), true, 20),
        "naudio-polled" => new WasapiCapture(Mic(), false, 500),
        "new" => new SharedCapture(Mic(), 20),
        "new-polled" => new SharedCapture(Mic(), 500, polled: true),
        _ => throw new ArgumentException(which)
    };
    capture.RecordingStopped += (_, e) => Console.WriteLine($"stopped: {(e.Exception == null ? "no error" : AudioDevices.Describe(e.Exception))}");
    capture.StartRecording();
    Console.WriteLine("recording");
    Console.In.ReadLine();
    capture.Dispose();
    Console.WriteLine("survived");
}

// All of them listen at the same time, each in a process of its own. NAudio's
// are there for comparison: what happens to them is only written down.
void Crash(string cause)
{
    Machine.StartAudio();
    var victims = new[] { "naudio", "naudio-polled", "new", "new-polled" }.Select(name => new Child(name, cause)).ToArray();
    foreach (var victim in victims) Check(victim.WaitForLine("recording"), $"{victim.Name} is recording");
    Thread.Sleep(1000);
    Console.WriteLine($"=== {cause}");
    Machine.Break(cause);
    Thread.Sleep(3000);
    foreach (var victim in victims)
    {
        string state = victim.HasExited ? $"CRASHED (0x{victim.ExitCode:X8})" : "still runs";
        bool closed = victim.HasExited || victim.Close();
        string end = victim.Lines.FirstOrDefault(l => l.StartsWith("stopped: ")) ?? "nothing";
        string what = $"{cause}: {victim.Name} {state}, reported {end}";
        if (victim.Name.StartsWith("new")) Check(!state.StartsWith("CRASHED") && closed && end != "nothing", what);
        else if (cause == Machine.StopFails) Check(state.StartsWith("CRASHED"), what); // the reason for all this
        else Console.WriteLine("      " + what + (closed ? "" : ", does not close"));
        if (state.StartsWith("CRASHED"))
            foreach (var line in victim.Lines.Where(l => l.Contains("Unhandled") || l.Contains("   at "))) Console.WriteLine("        | " + line);
        victim.Dispose();
    }
    Machine.Repair(cause);
}

// ---------- the whole engine ----------

void Engine(string latency)
{
    var engine = new AudioEngine();
    engine.SetLatencyMode(latency);
    engine.SetMicGain(0.1f); // the output comes back in through the cable: keep that from building up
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
            Check(input is > -36 and < -28, $"{when}: input {input:0.0} dB, output {output:0.0} dB (a tone of -12 dB is playing, mic volume 10%)");
            Check(flow is { Rate: > 0.95 and < 1.05 }, $"{when}: the mic delivers {flow?.Rate:0.000} of its rate, exclusive: {flow?.Exclusive}");
        }
    }

    var (mic, speaker) = (Mic(), Speaker());
    engine.Start(mic, speaker);
    Console.WriteLine($"      {latency}: {engine.CaptureNote ?? "shared"}, {engine.EstimatedLatencyMs} ms");
    if (latency == "Lowest") Check(engine.CaptureFlow?.Exclusive == true, "exclusive mode opened");
    HearsTheTone("before");

    Machine.StopAudio();
    SpinWait.SpinUntil(() => captureError != null && outputError != null, 10_000);
    Check(captureError != null && engine.CaptureLost, $"the mic's failure is reported: {(captureError == null ? "no" : AudioDevices.Describe(captureError))}");
    Check(outputError != null && engine.OutputLost, $"the output's failure is reported: {(outputError == null ? "no" : AudioDevices.Describe(outputError))}");
    try
    {
        engine.Start(mic, speaker);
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

    if (latency == "Lowest")
    {
        engine.Stop(); // it has the mic to itself: nobody else can listen in
        return;
    }

    // The other way round: something MicFX plays has to come out at the far end.
    engine.SetMicGain(0);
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
        Machine.Break("unplugged");
        Thread.Sleep(2000);
        Machine.Repair("unplugged");
        Thread.Sleep(3000);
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
