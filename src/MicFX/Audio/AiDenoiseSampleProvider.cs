using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>The noise suppression models to choose from.</summary>
public enum AiDenoiseEngine
{
    /// <summary>DeepFilterNet3, with RNNoise as a second opinion: the better voice, 30 ms of delay.</summary>
    DeepFilterNet,

    /// <summary>RNNoise v0.2: a quarter of the processor time, 20 ms of delay.</summary>
    RnNoise,
}

/// <summary>
/// AI noise suppression: runs a mono microphone at 48 kHz through one of two
/// models in frames of 480 samples (10 ms). What the raw models do not have:
/// <list type="bullet">
/// <item><see cref="MaxReductionDb"/> blends the untreated signal back in, so
/// noise is reduced by at most that much. The dry path is delayed to match the
/// model's output exactly — without that the blend comb-filters the voice.</item>
/// <item><see cref="VoiceGateEnabled"/> silences the output between phrases
/// using the model's own speech score.</item>
/// <item>Switching on, off or between the models is a 10 ms crossfade. The
/// model coming in first listens for a moment while the old signal plays on, so
/// neither its delay nor its start is heard.</item>
/// </list>
/// Off, it passes the source through: no work, no delay, bit-exact.
///
/// The properties may be set while audio runs, from one thread at a time. That
/// thread also pays for creating a model on its first use; call
/// <see cref="WarmUp"/> on a worker thread before, so that it takes no time.
/// </summary>
public sealed class AiDenoiseSampleProvider : ISampleProvider, IDisposable
{
    private const int FrameSize = 480;

    /// <summary>At or above this, <see cref="MaxReductionDb"/> means "no limit".</summary>
    public const float MaxReductionUnlimited = 60f;

    /// <summary>
    /// How long a model listens before it takes over. Its first frames are its
    /// delay; after that both models need a moment to tell noise from voice.
    /// </summary>
    private const int WarmUpFrames = 30;

    private const int GateHoldMs = 200;

    private static readonly float[] fadeIn = MakeFade();

    private readonly ISampleProvider source;
    private readonly float[] input = new float[FrameSize];
    private readonly float[] frame = new float[FrameSize]; // the finished frame that Read hands out
    private readonly Lane?[] lanes = new Lane?[2];

    private bool enabled;
    private AiDenoiseEngine engine;
    private volatile bool disposed;
    private volatile bool gateEnabled;
    private volatile Lane? wanted;    // null: plain pass-through

    // Audio thread only from here on.
    private bool started, running;
    private int frameRead = FrameSize; // everything handed out
    private Lane? current, next;       // null: the dry signal
    private bool switching;
    private int warmUpLeft;

    public AiDenoiseSampleProvider(ISampleProvider source)
    {
        if (source.WaveFormat.Channels != 1)
            throw new ArgumentException("The noise suppression takes a mono signal; fold the microphone to mono first.", nameof(source));
        if (source.WaveFormat.SampleRate != 48000)
            throw new ArgumentException("The noise suppression needs 48 kHz.", nameof(source));
        this.source = source;
    }

    public WaveFormat WaveFormat => source.WaveFormat;

    /// <summary>True when a model can be used on this machine. Loads it on first use.</summary>
    public static bool IsAvailable(AiDenoiseEngine engine) => engine == AiDenoiseEngine.RnNoise
        ? RnNoiseDenoiser.IsAvailable
        : DeepFilterNetDenoiser.IsAvailable;

    /// <summary>Why a model cannot be used, when IsAvailable is false.</summary>
    public static string? UnavailableReason(AiDenoiseEngine engine) => engine == AiDenoiseEngine.RnNoise
        ? RnNoiseDenoiser.UnavailableReason
        : DeepFilterNetDenoiser.UnavailableReason;

    /// <summary>Whether the noise is being removed. Stays off when the chosen model is not available.</summary>
    public bool Enabled
    {
        get => enabled && IsAvailable(engine) && !disposed;
        set
        {
            enabled = value;
            Choose();
        }
    }

    /// <summary>The model that removes the noise.</summary>
    public AiDenoiseEngine Engine
    {
        get => engine;
        set
        {
            engine = value;
            Choose();
        }
    }

    /// <summary>
    /// Upper bound on noise reduction in dB (6–60). Below
    /// <see cref="MaxReductionUnlimited"/> the delay-matched dry signal is mixed
    /// in at that level; lower values sound more natural but leave more noise.
    /// </summary>
    public float MaxReductionDb { get; set; } = MaxReductionUnlimited;

    /// <summary>Silence the output between phrases using the model's speech score.</summary>
    public bool VoiceGateEnabled
    {
        get => gateEnabled;
        set => gateEnabled = value;
    }

    /// <summary>Speech score of the most recent frame, 0..1; the scale differs between the models.</summary>
    public float LastVoiceProbability { get; private set; }

    /// <summary>The delay this stage adds, in samples: the chosen model's while enabled, otherwise none.</summary>
    public int DelaySamples => wanted?.Denoiser.DelaySamples ?? 0;

    private void Choose()
    {
        if (!enabled || disposed || !IsAvailable(engine))
        {
            wanted = null;
            return;
        }
        wanted = lanes[(int)engine] ??= NewLane(engine);
    }

    /// <summary>
    /// A model with its voice gate settings. They were measured on 8 people
    /// reading (EARS) at 10 and 20 dB above six recorded noises (fan, vacuum
    /// cleaner, washing machine, two keyboards, mouse), with noise alone before
    /// and after, and on the noises by themselves from -70 to -30 dBFS. Speech is
    /// every frame within 25 dB of the loud ones; the hold is 200 ms.
    /// <code>
    ///                          open  close  speech kept   open during noise
    ///                                       10 dB  20 dB  around speech  alone
    /// DeepFilterNet            0.4   0.2    99.3%  99.7%      0.5%       0.2%
    ///   without RNNoise's say  0.4   0.2    99.3%  99.8%      2.0%       0.0%
    ///   0.5 to open            0.5   0.2    98.8%  99.7%      0.5%       0.0%
    /// RNNoise                  0.95  0.5    99.5%  99.8%      3.9%       2.5%
    ///   as in 1.13             0.6   0.6    99.7%  99.9%      7.9%       6.8%
    /// </code>
    /// With DeepFilterNet only single clicks of a mouse or a keyboard still open
    /// it, for the length of the hold. RNNoise takes the vacuum cleaner and hard
    /// key strokes for speech at any threshold; going above 0.95 costs whispers.
    /// Voices at -60 dBFS keep 99% with both.
    /// </summary>
    private static Lane NewLane(AiDenoiseEngine engine) => engine == AiDenoiseEngine.RnNoise
        ? new Lane(new RnNoiseDenoiser(), openThreshold: 0.95f, closeThreshold: 0.5f)
        : new Lane(new DeepFilterNetDenoiser(), openThreshold: 0.4f, closeThreshold: 0.2f);

    private static float[] MakeFade()
    {
        var fade = new float[FrameSize];
        for (int i = 0; i < FrameSize; i++)
            fade[i] = 0.5f - 0.5f * MathF.Cos(MathF.PI * (i + 0.5f) / FrameSize);
        return fade;
    }

    /// <summary>
    /// Loads both models and compiles their code on the calling thread, so
    /// that neither the UI nor the audio thread has to wait for it later.
    /// </summary>
    public static void WarmUp()
    {
        var random = new Random(1);
        var noise = new float[FrameSize];
        foreach (var engine in new[] { AiDenoiseEngine.DeepFilterNet, AiDenoiseEngine.RnNoise })
        {
            if (!IsAvailable(engine)) continue;
            var lane = NewLane(engine);
            lane.Reset(gateOpen: false);
            for (int n = 0; n < 40; n++)
            {
                for (int i = 0; i < noise.Length; i++) noise[i] = 0.02f * (float)(random.NextDouble() - 0.5);
                lane.Process(noise, 24f, gated: true);
            }
            lane.Denoiser.Dispose();
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (!running)
        {
            var first = wanted;
            if (first == null)
            {
                started = true;
                return source.Read(buffer, offset, count);
            }
            running = true;
            switching = false;
            current = null;
            if (!started)
            {
                // Nothing was played yet that would need a crossfade.
                started = true;
                current = first;
                first.Reset(gateOpen: !gateEnabled);
            }
        }

        int written = 0;
        while (written < count)
        {
            if (frameRead == FrameSize)
            {
                if (current == null && !switching && wanted == null)
                {
                    // Off, and the last frame has been handed out: back to passing through.
                    running = false;
                    return written + source.Read(buffer, offset + written, count - written);
                }
                int got = ReadFull(input);
                if (got == 0) break;
                Array.Clear(input, got, FrameSize - got);
                ProcessFrame();
                frameRead = 0;
            }
            int n = Math.Min(FrameSize - frameRead, count - written);
            Array.Copy(frame, frameRead, buffer, offset + written, n);
            frameRead += n;
            written += n;
        }
        return written;
    }

    private int ReadFull(float[] dest)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int n = source.Read(dest, total, dest.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private void ProcessFrame()
    {
        var want = wanted;
        if (switching && want != next) switching = false; // changed again before the last change was done
        if (!switching && want != current)
        {
            switching = true;
            next = want;
            // The dry signal has nothing to warm up.
            warmUpLeft = want == null ? 0 : WarmUpFrames;
            want?.Reset(gateOpen: !gateEnabled);
        }

        bool gated = gateEnabled;
        float maxReductionDb = MaxReductionDb;
        current?.Process(input, maxReductionDb, gated);
        if (switching) next?.Process(input, maxReductionDb, gated);

        var from = current?.Output ?? input;
        if (switching && warmUpLeft-- == 0)
        {
            var to = next?.Output ?? input;
            for (int i = 0; i < FrameSize; i++) frame[i] = from[i] + (to[i] - from[i]) * fadeIn[i];
            current = next;
            switching = false;
        }
        else
        {
            Array.Copy(from, frame, FrameSize);
        }
        LastVoiceProbability = current?.Score ?? 0f;
    }

    public void Dispose()
    {
        disposed = true;
        wanted = null;
        foreach (var lane in lanes) lane?.Denoiser.Dispose();
    }

    /// <summary>One model with what has to run in step with it: the delayed dry signal and the voice gate.</summary>
    private sealed class Lane
    {
        public readonly IFrameDenoiser Denoiser;
        public readonly float[] Output = new float[FrameSize];
        private readonly float[] dryLine;
        private readonly VoiceGate gate;
        private int dryPos;
        private float dryMix;

        public float Score { get; private set; }

        public Lane(IFrameDenoiser denoiser, float openThreshold, float closeThreshold)
        {
            Denoiser = denoiser;
            dryLine = new float[denoiser.DelaySamples];
            gate = new VoiceGate(48000, 1, openThreshold, closeThreshold, GateHoldMs);
        }

        public void Reset(bool gateOpen)
        {
            Denoiser.Reset();
            Array.Clear(dryLine);
            dryPos = 0;
            dryMix = float.NaN;
            Score = 0f;
            gate.Reset(gateOpen);
        }

        public void Process(float[] input, float maxReductionDb, bool gated)
        {
            Score = Denoiser.Process(input, Output);

            float target = maxReductionDb >= MaxReductionUnlimited ? 0f : MathF.Pow(10f, -maxReductionDb / 20f);
            if (float.IsNaN(dryMix)) dryMix = target;
            float step = (target - dryMix) / FrameSize; // a moving slider must not step the level
            for (int i = 0; i < FrameSize; i++)
            {
                // Read the sample written one model delay ago, then replace it:
                // the dry path lines up exactly with the model's output.
                float dry = dryLine[dryPos];
                dryLine[dryPos] = input[i];
                if (++dryPos == dryLine.Length) dryPos = 0;
                float mix = dryMix + step * (i + 1);
                Output[i] = (1f - mix) * Output[i] + mix * dry;
            }
            dryMix = target;

            gate.ProcessFrame(Output, 0, FrameSize, Score, bypass: !gated);
        }
    }
}
