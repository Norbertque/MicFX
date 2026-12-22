using System.Runtime.CompilerServices;

namespace MicFX.Audio;

/// <summary>
/// DeepFilterNet3 (Schröter et al., github.com/Rikorose/DeepFilterNet):
/// removes noise from 48 kHz speech in 10 ms steps. This class is the signal
/// processing around <see cref="DeepFilterNetwork"/>: a 20 ms short-time
/// Fourier transform, the input features, and the model's two answers applied
/// to the spectrum: a gain for each of 32 bands, and below 4.8 kHz a complex
/// filter over five frames that restores the harmonics of the voice.
///
/// On recorded speech the output differs from the published model in ONNX
/// Runtime by 60 to 78 dB less than its own level, all of it from storing the
/// weights in half precision (with the original weights rounded the same way
/// the two agree to 83 dB and better). Two deliberate
/// differences to the official real-time code:
/// <list type="bullet">
/// <item>Every stage runs on every frame. The official code skips stages by
/// the estimated local SNR, which costs audible voice quality (3.6 to 3.2 in a
/// listening-score model).</item>
/// <item>The feature normalisation cannot decay to zero. In long digital
/// silence the official code ends up dividing 0 by 0 and stays silent for good
/// (upstream issue 713).</item>
/// </list>
///
/// Real-time safe: no allocations, locks or exceptions after construction.
/// </summary>
public sealed class DeepFilterNet
{
    /// <summary>Samples per call: 10 ms at 48 kHz.</summary>
    public const int FrameSize = 480;

    /// <summary>How far the output lags the input: one frame of overlap-add plus the model's lookahead of two.</summary>
    public const int DelaySamples = 1440;

    private const int Size = RealFft960.Size;
    private const int Bins = RealFft960.Bins;
    private const int Bands = DeepFilterNetwork.Bands;
    private const int DfBins = DeepFilterNetwork.DfBins;
    private const int DfOrder = DeepFilterNetwork.DfOrder;
    private const int Lookahead = 2;

    /// <summary>Weight of the newest frame in the running means of the features (time constant 1 s).</summary>
    private const float NormStep = 0.01f;

    /// <summary>
    /// Lowest value of the running mean that the spectrum is divided by (its
    /// square root). 16-bit silence with one bit of noise is a thousand times
    /// above it, so it only matters in digital silence.
    /// </summary>
    private const float NormFloor = 1e-10f;

    // ERB-spaced bands: this many bins each.
    private static readonly int[] BandWidths =
    {
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 5, 5, 7, 7, 8, 10, 12, 13, 15, 18, 20, 24, 28, 31, 37, 42, 50, 56, 67
    };

    private const int LevelFirstBin = 2, LevelLastBin = 199;   // 100 Hz to 10 kHz
    private const float SilenceDb = -114f;                     // what LevelDb makes of digital silence

    private static readonly float[] window = MakeWindow();

    internal readonly DeepFilterNetwork Network;
    private readonly RealFft960 fft = new();
    private readonly float[] samples = new float[Size];      // the last two input frames
    private readonly float[] windowed = new float[Size];
    private readonly float[][] specRe = NewFrames(), specIm = NewFrames(); // the last five spectra
    private readonly float[] frameGainDb = new float[DfOrder];
    private readonly float[] outRe = new float[Bins], outIm = new float[Bins];
    private readonly float[] overlap = new float[FrameSize];
    private readonly float[] bandMean = new float[Bands], binMean = new float[DfBins];
    internal readonly float[] BandFeatures = new float[Bands];
    internal readonly float[] ReFeatures = new float[DfBins], ImFeatures = new float[DfBins];
    private readonly float[] otherSamples = new float[Size]; // the last two frames of the second opinion
    private readonly float[] otherRe = new float[Bins], otherIm = new float[Bins];
    private readonly VoiceSafeguard safeguard = new();
    private int newest;       // index of the newest spectrum
    private int framesSeen;   // counts up to Lookahead

    /// <summary>
    /// Keeps voices that the model takes for noise, see <see cref="VoiceSafeguard"/>.
    /// Off, the output is the model's own.
    /// </summary>
    public bool KeepVoice { get; set; }

    /// <summary>The model's estimate of the local signal-to-noise ratio of the last frame, -15..35 dB.</summary>
    public float LocalSnrDb { get; private set; } = -15f;

    /// <summary>Level of the last frame between 100 Hz and 10 kHz in dBFS (RMS), before the noise was removed.</summary>
    public float InputLevelDb { get; private set; } = SilenceDb;

    /// <summary>True when the last frame was clear speech that the model left alone.</summary>
    public bool ClearSpeech => safeguard.ClearSpeech;

    /// <summary>How far the safeguard replaces the model's output in the last frame, 0..1.</summary>
    public float SafeguardMix => safeguard.Active;

    /// <summary>
    /// Level of the talker's voice between 100 Hz and 10 kHz in dBFS (RMS),
    /// following the louder parts of clear speech; NaN before any was heard.
    /// </summary>
    public float TalkerLevelDb => safeguard.TalkerLevelDb;

    /// <param name="portable">Use the Vector&lt;T&gt; kernels even where AVX2 is available (for the tests).</param>
    public DeepFilterNet(bool portable = false)
    {
        Network = new DeepFilterNetwork(DeepFilterNetWeights.Shared, portable);
        Reset();
    }

    /// <summary>
    /// Loads the weights and compiles everything on the calling thread, so
    /// that the audio thread neither waits for that nor starts out in slow
    /// code. Call it on a worker thread at start-up. Takes about 0.2 s.
    /// </summary>
    public static void WarmUp()
    {
        var model = new DeepFilterNet { KeepVoice = true };
        var frame = new float[FrameSize];
        var random = new Random(1);
        for (int n = 0; n < 40; n++)
        {
            for (int i = 0; i < frame.Length; i++) frame[i] = 0.02f * (float)(random.NextDouble() - 0.5);
            model.Process(frame, frame);
        }
    }

    private static float[] MakeWindow()
    {
        // The Vorbis window: its square and that of its other half add up to 1.
        var w = new float[Size];
        for (int i = 0; i < Size; i++)
        {
            double s = Math.Sin(Math.PI * (i + 0.5) / Size);
            w[i] = (float)Math.Sin(Math.PI / 2 * s * s);
        }
        return w;
    }

    private static float[][] NewFrames()
    {
        var frames = new float[DfOrder][];
        for (int i = 0; i < frames.Length; i++) frames[i] = new float[Bins];
        return frames;
    }

    /// <summary>
    /// Forgets everything heard so far, the spectra waiting in the lookahead
    /// included (left in place, they would replay old speech; upstream issue 719).
    /// </summary>
    public void Reset()
    {
        Network.Reset();
        Array.Clear(samples);
        for (int i = 0; i < DfOrder; i++)
        {
            Array.Clear(specRe[i]);
            Array.Clear(specIm[i]);
        }
        Array.Clear(frameGainDb);
        Array.Clear(overlap);
        for (int b = 0; b < Bands; b++) bandMean[b] = -60f - 30f * b / (Bands - 1);
        for (int k = 0; k < DfBins; k++) binMean[k] = 0.001f - 0.0009f * k / (DfBins - 1);
        Array.Clear(otherSamples);
        safeguard.Reset();
        newest = 0;
        framesSeen = 0;
        LocalSnrDb = -15f;
        InputLevelDb = SilenceDb;
    }

    /// <summary>
    /// Takes the next 480 samples and writes the 480 that are
    /// <see cref="DelaySamples"/> older, with the noise removed. Input and
    /// output may be the same memory.
    /// </summary>
    /// <param name="gainDb">Gain already applied to this input at its end. It may change from call to
    /// call: the running means follow it, and the levels this class reports are those before it.</param>
    /// <param name="other">What RNNoise made of the same input: its latest 480 samples, which are 960
    /// behind the input. Empty when it is not running.</param>
    /// <param name="otherProbability">RNNoise's speech probability from the same call.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Process(ReadOnlySpan<float> input, Span<float> output, float gainDb = 0f,
        ReadOnlySpan<float> other = default, float otherProbability = 0f)
    {
        float gainChangeDb = framesSeen == 0 ? 0f : gainDb - frameGainDb[newest];
        Analyse(input, gainDb);
        ComputeFeatures(gainChangeDb);
        LocalSnrDb = Network.Process(BandFeatures, ReFeatures, ImFeatures);

        // The answer is for the frame two back.
        int centre = Older(Lookahead);
        ApplyMask(specRe[centre], specIm[centre]);
        ApplyFilter();
        if (framesSeen < Lookahead) framesSeen++;
        else KeepVoices(specRe[centre], specIm[centre], frameGainDb[centre], other, otherProbability);

        Synthesise(output);
    }

    /// <summary>Index of the spectrum this many frames before the newest.</summary>
    private int Older(int frames) => (newest + DfOrder - frames) % DfOrder;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Analyse(ReadOnlySpan<float> input, float gainDb)
    {
        samples.AsSpan(FrameSize).CopyTo(samples);
        var fresh = samples.AsSpan(FrameSize, FrameSize);
        for (int i = 0; i < fresh.Length; i++)
        {
            // Fading filters upstream end in denormal numbers, which are many times
            // slower to compute with; a broken driver can send NaN. Both count as silence.
            float a = MathF.Abs(input[i]);
            fresh[i] = a > 1e-15f && a < 1e6f ? input[i] : 0f;
        }
        for (int i = 0; i < Size; i++) windowed[i] = samples[i] * window[i] * (1f / Size);
        newest = (newest + 1) % DfOrder;
        fft.Forward(windowed, specRe[newest], specIm[newest]);
        frameGainDb[newest] = gainDb;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ComputeFeatures(float gainChangeDb)
    {
        var re = specRe[newest];
        var im = specIm[newest];
        if (gainChangeDb != 0f)
        {
            // The features are relative to the mean of the last second. A gain change must
            // move that mean along, or the model sees the noise and the voice jump in level.
            for (int b = 0; b < Bands; b++) bandMean[b] += gainChangeDb;
            float scale = MathF.Pow(10f, gainChangeDb / 20f);
            for (int k = 0; k < DfBins; k++) binMean[k] *= scale;
        }
        for (int b = 0, k = 0; b < Bands; b++)
        {
            int width = BandWidths[b];
            float power = 0f;
            for (int end = k + width; k < end; k++) power += re[k] * re[k] + im[k] * im[k];
            float level = 10f * MathF.Log10(power / width + 1e-10f);
            bandMean[b] = level * NormStep + bandMean[b] * (1f - NormStep);
            BandFeatures[b] = (level - bandMean[b]) / 40f;
        }
        for (int k = 0; k < DfBins; k++)
        {
            float size = MathF.Sqrt(re[k] * re[k] + im[k] * im[k]);
            binMean[k] = MathF.Max(size * NormStep + binMean[k] * (1f - NormStep), NormFloor);
            float scale = 1f / MathF.Sqrt(binMean[k]);
            ReFeatures[k] = re[k] * scale;
            ImFeatures[k] = im[k] * scale;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ApplyMask(float[] re, float[] im)
    {
        for (int b = 0, k = 0; b < Bands; b++)
        {
            float gain = Network.Mask[b];
            for (int end = k + BandWidths[b]; k < end; k++)
            {
                outRe[k] = re[k] * gain;
                outIm[k] = im[k] * gain;
            }
        }
    }

    /// <summary>The lowest 96 bins: a five-tap complex filter over the noisy frames, from four back to the newest.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ApplyFilter()
    {
        Array.Clear(outRe, 0, DfBins);
        Array.Clear(outIm, 0, DfBins);
        var taps = Network.Coefficients;
        for (int tap = 0; tap < DfOrder; tap++)
        {
            int frame = Older(DfOrder - 1 - tap);
            var re = specRe[frame];
            var im = specIm[frame];
            for (int k = 0, i = 2 * tap; k < DfBins; k++, i += 2 * DfOrder)
            {
                float cr = taps[i], ci = taps[i + 1];
                outRe[k] += re[k] * cr - im[k] * ci;
                outIm[k] += re[k] * ci + im[k] * cr;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Synthesise(Span<float> output)
    {
        fft.Inverse(outRe, outIm, windowed);
        for (int i = 0; i < Size; i++) windowed[i] *= window[i];
        for (int i = 0; i < FrameSize; i++) output[i] = overlap[i] + windowed[i];
        windowed.AsSpan(FrameSize).CopyTo(overlap);
    }

    /// <summary>Tracks the talker's level and applies the safeguard to the output spectrum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void KeepVoices(float[] re, float[] im, float gainDb, ReadOnlySpan<float> other, float otherProbability)
    {
        float before = LevelDb(re, im) - gainDb, after = LevelDb(outRe, outIm) - gainDb;
        InputLevelDb = before;
        safeguard.Follow(before, after, LocalSnrDb);
        if (!KeepVoice) return;

        if (other.IsEmpty)
        {
            MixIn(re, im, safeguard.KeepLoudVoice(before, after));
            return;
        }
        // RNNoise lags one frame less, so with its newest frame it has just
        // finished the 960 samples that this spectrum covers: no extra delay.
        otherSamples.AsSpan(FrameSize).CopyTo(otherSamples);
        other[..FrameSize].CopyTo(otherSamples.AsSpan(FrameSize));
        float otherLevel = float.NegativeInfinity;
        if (safeguard.NeedsSecondOpinion(otherProbability))
        {
            for (int i = 0; i < Size; i++) windowed[i] = otherSamples[i] * window[i] * (1f / Size);
            fft.Forward(windowed, otherRe, otherIm);
            otherLevel = LevelDb(otherRe, otherIm) - gainDb;
        }
        MixIn(otherRe, otherIm, safeguard.SecondOpinion(after, otherLevel, otherProbability));
    }

    private void MixIn(float[] re, float[] im, float share)
    {
        if (share == 0f) return;
        float rest = 1f - share;
        for (int k = 0; k < Bins; k++)
        {
            outRe[k] = outRe[k] * rest + re[k] * share;
            outIm[k] = outIm[k] * rest + im[k] * share;
        }
    }

    /// <summary>RMS level in dBFS of what a spectrum holds between 100 Hz and 10 kHz.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float LevelDb(float[] re, float[] im)
    {
        float power = 0f;
        for (int k = LevelFirstBin; k <= LevelLastBin; k++) power += re[k] * re[k] + im[k] * im[k];
        // The window and the transform's scale leave a quarter of the signal's power.
        return 10f * MathF.Log10(4f * power + 4e-12f); // SilenceDb for zero
    }
}
