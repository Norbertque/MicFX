using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MicFX.Audio;

/// <summary>One meter update: levels in dB plus clip warnings.</summary>
public readonly record struct LevelReport(float InputDb, float OutputDb, bool InputHot, bool OutputLimited);

/// <summary>
/// Owns the whole real-time graph:
///
///   mic capture → resample to the output's clock → mono, low cut → noise suppression
///     → gain → meter → gate → AI voice → EQ → spectrum tap → leveler → stereo → tee ─┐
///                                                                                    ├→ master → limiter → meter → output
///   soundboard clips → sub-mixer → soundboard volume → tee ──────────────────────────┘
///
/// The two tees feed the monitor output through independent volume controls,
/// so the user can hear the soundboard loudly while keeping their own voice
/// quiet (or off) in their headphones.
///
/// Everything runs at 48 kHz IEEE float, the voice in mono and the rest in
/// stereo. Parameter setters are safe to call from the UI thread while the graph
/// is running, and are remembered so a later Start() picks them up.
/// </summary>
public class AudioEngine : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    private WasapiCapture? capture;
    private WasapiOut? output;
    private WasapiOut? monitorOutput;
    private WasapiOut? previewOutput;
    private AudioFileReader? previewReader;

    private BufferedWaveProvider? micBuffer;
    private BufferedResamplingSampleProvider? micReader;
    private BufferedWaveProvider? monitorVoiceBuffer;
    private BufferedWaveProvider? monitorSoundBuffer;
    private MixingSampleProvider? soundMixer;

    private VolumeSampleProvider? micVolume;
    private VolumeSampleProvider? soundboardVolume;
    private VolumeSampleProvider? masterVolume;
    private VolumeSampleProvider? monitorVoiceVolume;
    private VolumeSampleProvider? monitorSoundVolume;
    private AiDenoiseSampleProvider? aiDenoise;
    private NoiseSuppressionSampleProvider? denoise;
    private NoiseGateSampleProvider? gate;
    private AiVoiceSampleProvider? aiVoice;
    private EqualizerSampleProvider? eq;
    private SpectrumTapSampleProvider? spectrumTap;
    private CompressorSampleProvider? compressor;
    private TeeSampleProvider? voiceTee;
    private TeeSampleProvider? soundTee;

    // StartPosition: where playback began (after a skipped lead-in), for progress.
    private readonly List<(ISampleProvider Tail, AudioFileReader Reader, long StartPosition)> activeClips = new();
    private readonly object clipLock = new();

    // Last known parameters, applied on the next Start() when the graph is down.
    private float micGain = 1f;
    private float master = 1f;
    private float soundVol = 0.8f;
    private float[] eqGains = new float[10];
    private int eqBandCount = 10;
    private bool gateEnabled;
    private bool aiVoiceEnabled;
    private VoiceStream? aiVoiceStream;
    private float gateThresholdDb = -45f;
    private bool denoiseEnabled;
    private float denoiseStrengthDb = 18f;
    private string denoiseMode = "Ai";
    private float aiMaxReductionDb = AiDenoiseSampleProvider.MaxReductionUnlimited;
    private bool voiceGateEnabled;
    private bool compEnabled;
    private float compAmount = 50f;
    private string latencyMode = "Normal";
    private float monitorVoice = 1f;
    private float monitorSound = 1f;

    private float lastInputDb = -100f;
    private bool inputHot;
    private PeakLimiterSampleProvider? outputLimiter;
    private DateTime lastInputSoundUtc = DateTime.UtcNow;

    public bool IsRunning { get; private set; }

    /// <summary>
    /// How long the input has been carrying pure digital silence. Used to
    /// notice that a virtual microphone has gone idle (e.g. the VR headset
    /// disconnected) even though the device itself is still present.
    /// </summary>
    public TimeSpan SinceInputSound => DateTime.UtcNow - lastInputSoundUtc;

    /// <summary>Set after Start(): e.g. "exclusive mic access" or a fallback warning.</summary>
    public string? CaptureNote { get; private set; }

    /// <summary>
    /// Set after Start() when the mic itself is what makes the voice dull. A
    /// Bluetooth headset sends 8 or 16 kHz sound while its microphone is in use,
    /// so everything above 4 or 8 kHz is missing, and no setting brings it back.
    /// </summary>
    public string? MicQualityNote { get; private set; }

    private int CaptureLatencyMs => latencyMode is "Low" or "Lowest" ? 10 : 20;
    private int OutputLatencyMs => latencyMode switch { "Lowest" => 20, "Low" => 25, _ => 50 };

    /// <summary>
    /// How much audio should still be buffered after a read at the worst
    /// moment: the scheduling jitter the capture buffer survives.
    /// </summary>
    private int BufferTargetMs => latencyMode is "Low" or "Lowest" ? 10 : 15;

    /// <summary>Windows moves shared-mode audio in packets of this length.</summary>
    private const int PacketMs = 10;

    /// <summary>Estimated mouth-to-output latency in ms, for display.</summary>
    public int EstimatedLatencyMs
    {
        get
        {
            // One packet from the device, what waits in the buffer (its target
            // plus about one read), the output, and the safety limiter's lookahead.
            double total = PacketMs + (micReader?.TargetMs ?? BufferTargetMs) + PacketMs + OutputLatencyMs + 1;
            if (denoiseEnabled) total += UsableAiEngine(denoiseMode) switch
            {
                AiDenoiseEngine.DeepFilterNet => 30,
                AiDenoiseEngine.RnNoise => 20,
                _ => 5, // spectral hop
            };
            if (compEnabled) total += CompressorSampleProvider.LookaheadMs;
            var stream = aiVoiceStream;
            if (aiVoiceEnabled && stream != null) total += stream.Timing.Delay * 1000 / SampleRate;
            return (int)Math.Round(total);
        }
    }

    /// <summary>Takes effect on the next Start(); the UI restarts the engine after changing it.</summary>
    public void SetLatencyMode(string mode) => latencyMode = mode;

    /// <summary>
    /// Raised from the audio thread roughly 20×/second with input and output
    /// peak levels in dB, whether the input came close to clipping (mic gain
    /// too hot) and whether the output limiter had to act (too loud overall).
    /// </summary>
    public event Action<LevelReport>? LevelsAvailable;

    /// <summary>Raised (from the audio thread) when a soundboard clip finishes or is stopped.</summary>
    public event Action<object>? ClipEnded;

    /// <summary>
    /// Raised when the monitor device stops on its own: switched off,
    /// unplugged, or reset by a format change. The monitor is already torn
    /// down; call SetMonitor again once the device is usable. NAudio posts
    /// this to the SynchronizationContext that SetMonitor ran on (the UI thread).
    /// </summary>
    public event Action<Exception>? MonitorFailed;

    /// <summary>
    /// Same for the main output (the virtual cable). The graph keeps running
    /// but nothing reaches the output until the engine is restarted.
    /// </summary>
    public event Action<Exception>? OutputFailed;

    /// <summary>Endpoint the monitor is playing on; null while it is off.</summary>
    public string? MonitorDeviceId { get; private set; }

    public bool MonitorPlaying => monitorOutput?.PlaybackState == PlaybackState.Playing;

    public AudioEngine() => _ = aiDenoiseReady; // starts it

    public void Start(MMDevice input, MMDevice render)
    {
        Stop();
        CaptureNote = null;
        if (denoiseEnabled && IsAiDenoise(denoiseMode))
            Task.WaitAny(new[] { aiDenoiseReady }, TimeSpan.FromSeconds(3));

        capture = StartCapture(input);
        var format = NormalizeFormat(capture.WaveFormat);
        if (format.Channels > 2)
            throw new NotSupportedException(
                $"Input device has {format.Channels} channels; only mono/stereo microphones are supported.");

        micBuffer = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true
        };
        lastInputSoundUtc = DateTime.UtcNow;
        MicQualityNote = format.SampleRate < 44100
            ? $"this mic only sends {format.SampleRate / 1000} kHz sound, as Bluetooth headsets do, so the voice stays dull"
            : null;
        capture.DataAvailable += (_, e) =>
        {
            AudioThreadPriority.Promote(); // raised on the capture thread
            if (!MicActivityProbe.IsDigitalSilence(e.Buffer, e.BytesRecorded))
                lastInputSoundUtc = DateTime.UtcNow;
            micBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
        };

        // Keep mouth-to-output latency bounded despite mic/output clock drift.
        micReader = new BufferedResamplingSampleProvider(micBuffer, SampleRate, BufferTargetMs);
        ISampleProvider mic = new VoiceInputSampleProvider(micReader); // mono from here on
        aiDenoise = new AiDenoiseSampleProvider(mic);
        denoise = new NoiseSuppressionSampleProvider(aiDenoise) { ReductionDb = denoiseStrengthDb };
        ApplyDenoise();
        mic = denoise;

        micVolume = new VolumeSampleProvider(mic) { Volume = micGain };
        var inputMeter = new MeteringSampleProvider(micVolume, SampleRate / 20);
        inputMeter.StreamVolume += (_, e) =>
        {
            float peak = MaxOf(e.MaxSampleValues);
            lastInputDb = ToDb(peak);
            if (peak >= 0.99f) inputHot = true; // sticky until the next report
        };

        gate = new NoiseGateSampleProvider(inputMeter) { Enabled = gateEnabled, ThresholdDb = gateThresholdDb };
        aiVoice = new AiVoiceSampleProvider(gate) { Enabled = aiVoiceEnabled, Stream = aiVoiceStream };
        eq = new EqualizerSampleProvider(aiVoice, eqBandCount, eqGains);
        spectrumTap = new SpectrumTapSampleProvider(eq);
        compressor = new CompressorSampleProvider(spectrumTap) { Enabled = compEnabled };
        compressor.SetAmount(compAmount);

        soundMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels))
        {
            ReadFully = true
        };
        soundMixer.MixerInputEnded += OnClipEnded;
        soundboardVolume = new VolumeSampleProvider(soundMixer) { Volume = soundVol };

        // Separate monitor taps for voice and soundboard, so each can have its
        // own level in the user's headphones.
        monitorVoiceBuffer = NewMonitorBuffer();
        monitorSoundBuffer = NewMonitorBuffer();
        voiceTee = new TeeSampleProvider(new MonoToStereoSampleProvider(compressor)) { Sink = monitorVoiceBuffer, Enabled = false };
        soundTee = new TeeSampleProvider(soundboardVolume) { Sink = monitorSoundBuffer, Enabled = false };

        var mainMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels))
        {
            ReadFully = true
        };
        mainMixer.AddMixerInput((ISampleProvider)voiceTee);
        mainMixer.AddMixerInput((ISampleProvider)soundTee);

        masterVolume = new VolumeSampleProvider(mainMixer) { Volume = master };
        // Last stage before the device: nothing leaves MicFX above -1 dBFS.
        outputLimiter = new PeakLimiterSampleProvider(masterVolume);
        var outputMeter = new MeteringSampleProvider(outputLimiter, SampleRate / 20);
        outputMeter.StreamVolume += (_, e) =>
        {
            // Both run on the audio thread: this callback fires inside the
            // same Read that drives the limiter.
            bool limited = outputLimiter?.ConsumeMaxGainReductionDb() > 0.5f;
            var report = new LevelReport(lastInputDb, ToDb(MaxOf(e.MaxSampleValues)), inputHot, limited);
            inputHot = false;
            LevelsAvailable?.Invoke(report);
        };

        var mainOut = new WasapiOut(render, AudioClientShareMode.Shared, true, OutputLatencyMs);
        // Stops we initiate carry no exception and happen after `output` has
        // been replaced, so only a failure of the live stream gets through.
        mainOut.PlaybackStopped += (_, e) =>
        {
            if (e.Exception != null && ReferenceEquals(mainOut, output))
                OutputFailed?.Invoke(e.Exception);
        };
        output = mainOut;
        // The output thread runs the whole effect chain: give it real-time priority.
        output.Init(new SampleToWaveProvider(new RealtimeThreadSampleProvider(outputMeter, micReader)));

        output.Play();
        IsRunning = true;
    }

    /// <summary>
    /// Opens and starts the capture device. In "Lowest" mode this tries WASAPI
    /// exclusive first (bypasses the Windows audio engine; fine here because
    /// only MicFX needs the raw mic), walking a list of common exclusive
    /// formats, then falls back to shared mode with a note.
    /// Recording is already running when this returns — the DataAvailable
    /// subscription is attached moments later, which only drops a few ms.
    /// </summary>
    private WasapiCapture StartCapture(MMDevice device)
    {
        int ms = CaptureLatencyMs;
        if (latencyMode == "Lowest")
        {
            var candidates = new[]
            {
                new WaveFormat(48000, 16, 2), new WaveFormat(48000, 16, 1),
                new WaveFormat(48000, 24, 2), new WaveFormat(48000, 24, 1),
                new WaveFormat(44100, 16, 2), new WaveFormat(44100, 16, 1),
            };
            foreach (var fmt in candidates)
            {
                var attempt = new WasapiCapture(device, true, ms)
                {
                    ShareMode = AudioClientShareMode.Exclusive,
                    WaveFormat = fmt
                };
                try
                {
                    attempt.StartRecording();
                    CaptureNote = "exclusive mic access";
                    return attempt;
                }
                catch
                {
                    attempt.Dispose();
                }
            }
            CaptureNote = "exclusive mode not supported by this mic — using shared";
        }

        var shared = new WasapiCapture(device, true, ms);
        shared.StartRecording();
        return shared;
    }

    private static BufferedWaveProvider NewMonitorBuffer() =>
        new(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true
        };

    /// <summary>
    /// Enable/disable monitoring on the given render device. Rebuilds the
    /// monitor chain, so call it only when the device or the on/off state
    /// changes — use SetMonitorVolumes for live level changes.
    /// </summary>
    public void SetMonitor(MMDevice? device, bool enabled)
    {
        StopMonitor();

        if (!IsRunning || !enabled || device == null ||
            voiceTee == null || soundTee == null ||
            monitorVoiceBuffer == null || monitorSoundBuffer == null)
            return;

        // The monitor device has its own clock too, so guard both taps against drift.
        monitorVoiceVolume = new VolumeSampleProvider(
            new BufferedResamplingSampleProvider(monitorVoiceBuffer, SampleRate, BufferTargetMs)) { Volume = monitorVoice };
        monitorSoundVolume = new VolumeSampleProvider(
            new BufferedResamplingSampleProvider(monitorSoundBuffer, SampleRate, BufferTargetMs)) { Volume = monitorSound };

        var monitorMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels))
        {
            ReadFully = true
        };
        monitorMixer.AddMixerInput((ISampleProvider)monitorVoiceVolume);
        monitorMixer.AddMixerInput((ISampleProvider)monitorSoundVolume);

        var opened = new WasapiOut(device, AudioClientShareMode.Shared, true, OutputLatencyMs);
        opened.PlaybackStopped += (_, e) =>
        {
            // Ignore our own stops (no exception) and stale instances.
            if (e.Exception == null || !ReferenceEquals(opened, monitorOutput)) return;
            StopMonitor();
            MonitorFailed?.Invoke(e.Exception);
        };
        monitorOutput = opened;
        try
        {
            // Monitor levels go up to 150% per source: protect the listener's ears too.
            opened.Init(new SampleToWaveProvider(
                new RealtimeThreadSampleProvider(new PeakLimiterSampleProvider(monitorMixer))));
            opened.Play();
        }
        catch
        {
            StopMonitor();
            throw;
        }
        MonitorDeviceId = device.ID;
        voiceTee.Enabled = true;
        soundTee.Enabled = true;
    }

    private void StopMonitor()
    {
        if (voiceTee != null) voiceTee.Enabled = false;
        if (soundTee != null) soundTee.Enabled = false;
        var old = monitorOutput;
        monitorOutput = null; // first, so its PlaybackStopped is recognised as stale
        MonitorDeviceId = null;
        monitorVoiceVolume = null;
        monitorSoundVolume = null;
        try { old?.Stop(); } catch { /* device may already be gone */ }
        old?.Dispose();
        monitorVoiceBuffer?.ClearBuffer();
        monitorSoundBuffer?.ClearBuffer();
    }

    /// <summary>Live monitor levels: how loud your own voice and the soundboard are in your headphones.</summary>
    public void SetMonitorVolumes(float voice, float soundboard)
    {
        monitorVoice = voice;
        monitorSound = soundboard;
        if (monitorVoiceVolume != null) monitorVoiceVolume.Volume = voice;
        if (monitorSoundVolume != null) monitorSoundVolume.Volume = soundboard;
    }

    public void Stop()
    {
        IsRunning = false;
        StopAllClips();
        StopMonitor();
        var oldOutput = output;
        output = null; // before stopping, so its PlaybackStopped is recognised as ours
        try { capture?.StopRecording(); } catch { }
        try { oldOutput?.Stop(); } catch { }
        capture?.Dispose();
        capture = null;
        oldOutput?.Dispose();
        if (soundMixer != null) soundMixer.MixerInputEnded -= OnClipEnded;
        micBuffer = null;
        micReader = null;
        monitorVoiceBuffer = null;
        monitorSoundBuffer = null;
        soundMixer = null;
        micVolume = null;
        soundboardVolume = null;
        masterVolume = null;
        outputLimiter = null;
        aiDenoise?.Dispose();
        aiDenoise = null;
        denoise = null;
        gate = null;
        aiVoice = null;
        eq = null;
        spectrumTap = null;
        compressor = null;
        voiceTee = null;
        soundTee = null;
    }

    // ---------- live parameters ----------

    public void SetMicGain(float value)
    {
        micGain = value;
        if (micVolume != null) micVolume.Volume = value;
    }

    public void SetMasterVolume(float value)
    {
        master = value;
        if (masterVolume != null) masterVolume.Volume = value;
    }

    public void SetSoundboardVolume(float value)
    {
        soundVol = value;
        if (soundboardVolume != null) soundboardVolume.Volume = value;
    }

    /// <summary>
    /// The AI voice: on/off and the stream to play through (null while the model
    /// loads, which is silent). Both change smoothly while audio runs.
    /// </summary>
    public void SetAiVoice(bool enabled, VoiceStream? stream)
    {
        aiVoiceEnabled = enabled;
        aiVoiceStream = stream;
        if (aiVoice != null)
        {
            aiVoice.Stream = stream;
            aiVoice.Enabled = enabled;
        }
    }

    public void SetGate(bool enabled, float thresholdDb)
    {
        gateEnabled = enabled;
        gateThresholdDb = thresholdDb;
        if (gate != null)
        {
            gate.Enabled = enabled;
            gate.ThresholdDb = thresholdDb;
        }
    }

    /// <summary>
    /// Compiling the models' code and loading their weights takes a moment, which
    /// the audio thread does not have. Started when the engine is created, long
    /// before most users press Start; Start() waits for it if it has to.
    /// </summary>
    private static readonly Task aiDenoiseReady = Task.Run(AiDenoiseSampleProvider.WarmUp);

    /// <summary>Whether a noise suppression mode is one of the AI engines ("Ai", "RnNoise") or not ("Spectral").</summary>
    public static bool IsAiDenoise(string mode) => mode is "Ai" or "RnNoise";

    /// <summary>
    /// The AI engine used for a mode: the chosen one, or the other one when it
    /// cannot be loaded. Null means spectral.
    /// </summary>
    private static AiDenoiseEngine? UsableAiEngine(string mode)
    {
        if (!IsAiDenoise(mode)) return null;
        var (wanted, other) = mode == "RnNoise"
            ? (AiDenoiseEngine.RnNoise, AiDenoiseEngine.DeepFilterNet)
            : (AiDenoiseEngine.DeepFilterNet, AiDenoiseEngine.RnNoise);
        return AiDenoiseSampleProvider.IsAvailable(wanted) ? wanted
            : AiDenoiseSampleProvider.IsAvailable(other) ? other
            : null;
    }

    /// <summary>What to tell the user when a mode's engine cannot be used on this machine; null when it can.</summary>
    public static string? DenoiseProblem(string mode)
    {
        if (!IsAiDenoise(mode)) return null;
        var wanted = mode == "RnNoise" ? AiDenoiseEngine.RnNoise : AiDenoiseEngine.DeepFilterNet;
        var used = UsableAiEngine(mode);
        if (used == wanted) return null;
        string instead = used switch
        {
            AiDenoiseEngine.DeepFilterNet => "AI (best)",
            AiDenoiseEngine.RnNoise => "AI light",
            _ => "spectral",
        };
        return $"This noise suppression is unavailable, using {instead} instead " +
               $"({AiDenoiseSampleProvider.UnavailableReason(wanted) ?? "unknown reason"}).";
    }

    public void SetDenoise(bool enabled, float strengthDb, string mode, float aiMaxReductionDb, bool voiceGate)
    {
        denoiseEnabled = enabled;
        denoiseStrengthDb = strengthDb;
        denoiseMode = mode;
        this.aiMaxReductionDb = aiMaxReductionDb;
        voiceGateEnabled = voiceGate;
        ApplyDenoise();
    }

    private void ApplyDenoise()
    {
        var ai = denoiseEnabled ? UsableAiEngine(denoiseMode) : null;
        if (aiDenoise != null)
        {
            aiDenoise.MaxReductionDb = aiMaxReductionDb;
            aiDenoise.VoiceGateEnabled = voiceGateEnabled;
            if (ai is { } engine) aiDenoise.Engine = engine;
            aiDenoise.Enabled = ai != null;
        }
        if (denoise != null)
        {
            denoise.Enabled = denoiseEnabled && ai == null;
            denoise.ReductionDb = denoiseStrengthDb;
        }
    }

    public void SetCompressor(bool enabled, float amount)
    {
        compEnabled = enabled;
        compAmount = amount;
        if (compressor != null)
        {
            compressor.Enabled = enabled;
            compressor.SetAmount(amount);
        }
    }

    public void SetEqGain(int band, float db)
    {
        if (band < 0 || band >= eqGains.Length) return;
        eqGains[band] = db;
        eq?.SetGain(band, db);
    }

    public void SetEqBands(int count, float[] gains)
    {
        eqBandCount = Math.Clamp(count, EqualizerSampleProvider.MinBands, EqualizerSampleProvider.MaxBands);
        eqGains = new float[eqBandCount];
        Array.Copy(gains, eqGains, Math.Min(gains.Length, eqGains.Length));
        eq?.SetBands(eqBandCount, eqGains);
    }

    // ---------- spectrum ----------

    /// <summary>Copies the newest post-EQ samples for the UI spectrum. False when not running.</summary>
    public bool CopySpectrumSamples(float[] dest)
    {
        var tap = spectrumTap;
        if (!IsRunning || tap == null) return false;
        tap.CopyLatest(dest);
        return true;
    }

    // ---------- soundboard ----------

    /// <summary>Starts a clip into the mic mix. Returns an opaque handle usable with StopClip.</summary>
    /// <summary>
    /// Starts a clip in the soundboard mix. <paramref name="startSeconds"/>
    /// skips a silent lead-in; loops return to that point. Returns a handle
    /// for StopClip/ClipProgress.
    /// </summary>
    public object? PlayClip(string path, float volume, bool loop, double startSeconds = 0)
    {
        if (!IsRunning || soundMixer == null) return null;

        var reader = new AudioFileReader(path);
        if (reader.WaveFormat.Channels > 2)
        {
            reader.Dispose();
            throw new NotSupportedException("Only mono/stereo audio files are supported.");
        }
        if (startSeconds > 0 && startSeconds < reader.TotalTime.TotalSeconds)
            reader.CurrentTime = TimeSpan.FromSeconds(startSeconds);
        long startPosition = reader.Position;

        ISampleProvider clip = reader;
        if (clip.WaveFormat.SampleRate != SampleRate)
            clip = new SincResamplingSampleProvider(clip, SampleRate);
        if (clip.WaveFormat.Channels == 1)
            clip = new MonoToStereoSampleProvider(clip);
        if (loop)
            clip = new LoopingSampleProvider(clip, reader, startPosition);
        var tail = new VolumeSampleProvider(clip) { Volume = volume };

        lock (clipLock)
            activeClips.Add((tail, reader, startPosition));
        soundMixer.AddMixerInput((ISampleProvider)tail);
        return tail;
    }

    /// <summary>Stops one clip previously started with PlayClip.</summary>
    public void StopClip(object handle)
    {
        if (handle is not ISampleProvider tail) return;
        try { soundMixer?.RemoveMixerInput(tail); } catch { }
        lock (clipLock)
        {
            int index = activeClips.FindIndex(c => ReferenceEquals(c.Tail, tail));
            if (index >= 0)
            {
                activeClips[index].Reader.Dispose();
                activeClips.RemoveAt(index);
            }
        }
        ClipEnded?.Invoke(handle);
    }

    private void OnClipEnded(object? sender, SampleProviderEventArgs e)
    {
        lock (clipLock)
        {
            int index = activeClips.FindIndex(c => ReferenceEquals(c.Tail, e.SampleProvider));
            if (index >= 0)
            {
                activeClips[index].Reader.Dispose();
                activeClips.RemoveAt(index);
            }
        }
        ClipEnded?.Invoke(e.SampleProvider);
    }

    public void StopAllClips()
    {
        List<(ISampleProvider Tail, AudioFileReader Reader, long StartPosition)> stopped;
        soundMixer?.RemoveAllMixerInputs();
        lock (clipLock)
        {
            stopped = new List<(ISampleProvider, AudioFileReader, long)>(activeClips);
            foreach (var clip in activeClips)
                clip.Reader.Dispose();
            activeClips.Clear();
        }
        foreach (var clip in stopped)
            ClipEnded?.Invoke(clip.Tail);
    }

    /// <summary>
    /// How far a playing clip has got, 0..1 (from where it started; loops
    /// wrap around), or null once it has ended. The reader runs slightly ahead
    /// of what is audible, which doesn't matter for a progress bar.
    /// </summary>
    public double? ClipProgress(object handle)
    {
        lock (clipLock)
        {
            foreach (var (tail, reader, start) in activeClips)
            {
                if (!ReferenceEquals(tail, handle)) continue;
                long span = reader.Length - start;
                return span > 0 ? Math.Clamp((double)(reader.Position - start) / span, 0, 1) : 1;
            }
        }
        return null;
    }

    /// <summary>
    /// Plays a clip to the monitor/default device only — never into the mic
    /// mix. Works even when the engine is stopped.
    /// </summary>
    public void PreviewClip(string path, float volume, MMDevice? device, double startSeconds = 0)
    {
        StopPreview();
        previewReader = new AudioFileReader(path) { Volume = volume };
        if (startSeconds > 0 && startSeconds < previewReader.TotalTime.TotalSeconds)
            previewReader.CurrentTime = TimeSpan.FromSeconds(startSeconds);
        var target = device ?? GetDefaultRender();
        if (target == null)
        {
            previewReader.Dispose();
            previewReader = null;
            throw new InvalidOperationException("No playback device available for preview.");
        }
        previewOutput = new WasapiOut(target, AudioClientShareMode.Shared, true, 100);
        previewOutput.Init(previewReader);
        previewOutput.Play();
    }

    public void StopPreview()
    {
        try { previewOutput?.Stop(); } catch { }
        previewOutput?.Dispose();
        previewOutput = null;
        previewReader?.Dispose();
        previewReader = null;
    }

    private static MMDevice? GetDefaultRender()
    {
        var enumerator = new MMDeviceEnumerator();
        return enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : null;
    }

    // ---------- helpers ----------

    private static float MaxOf(float[] values)
    {
        float max = 0f;
        foreach (var v in values)
            max = Math.Max(max, v);
        return max;
    }

    private static float ToDb(float amplitude) =>
        amplitude <= 1e-5f ? -100f : 20f * MathF.Log10(amplitude);

    /// <summary>
    /// WASAPI shared-mode formats usually arrive as WaveFormatExtensible; the
    /// NAudio sample-provider converters only understand the plain encodings,
    /// so translate while keeping the identical byte layout.
    /// </summary>
    private static WaveFormat NormalizeFormat(WaveFormat format)
    {
        if (format is WaveFormatExtensible ext)
        {
            return ext.SubFormat == IeeeFloatSubFormat
                ? WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels)
                : new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels);
        }
        return format;
    }

    public void Dispose()
    {
        Stop();
        StopPreview();
    }
}

/// <summary>Restarts its file reader whenever the chain runs dry, forever.</summary>
internal class LoopingSampleProvider : ISampleProvider
{
    private readonly ISampleProvider source;
    private readonly AudioFileReader reader;
    private readonly long loopStart;

    public WaveFormat WaveFormat => source.WaveFormat;

    /// <param name="loopStart">Reader position each loop starts from (after a skipped lead-in).</param>
    public LoopingSampleProvider(ISampleProvider source, AudioFileReader reader, long loopStart = 0)
    {
        this.source = source;
        this.reader = reader;
        this.loopStart = loopStart;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = source.Read(buffer, offset + total, count - total);
            if (n == 0)
            {
                if (reader.Position == loopStart) break; // nothing left to play — don't spin
                reader.Position = loopStart;
                continue;
            }
            total += n;
        }
        return total;
    }
}
