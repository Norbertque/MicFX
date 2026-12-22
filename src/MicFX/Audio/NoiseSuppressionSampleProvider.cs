using NAudio.Dsp;
using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Spectral noise suppression: a streaming STFT (512-point, 50% overlap,
/// sqrt-Hann analysis/synthesis) with a noise estimate per bin and Wiener gains
/// driven by a decision-directed a-priori SNR (Ephraim-Malah): the speech
/// estimate is smoothed over frames, so noise bins that momentarily poke above
/// the estimate do not open briefly and ring as "musical noise". Frames judged
/// to be noise only are held at the floor gain, so pauses carry the same noise,
/// just quieter by ReductionDb. Removes steady background noise (fans, hum, AC,
/// hiss). Adds ~5 ms latency. Pure managed code.
///
/// A frame is a pause when every bin looks like the noise estimate, not when
/// the frame is quiet: the mean of g - ln g - 1 over the voice range, with g the
/// bin's power over the estimate, is 0.58 +- 0.1 for the noise itself and goes
/// up when only a few bins stand out, as in /i/, /m/ or /s/. (Up to 1.13.0 the
/// average level decided, which took such sounds for pauses.) In speech the
/// noise estimate keeps following, weighted per bin by the probability that
/// there is no speech in it (Gerkmann and Hendriks 2012).
///
/// Measured on read speech of 8 people at ReductionDb = 18, 1.13.0 in brackets:
/// speech frames cut as pauses at 10 dB SNR 5% in white noise (88%), 5% in fan
/// noise (18%); the voice loses 1.4 dB (5.3) at 2-4 kHz and 2.4 dB (12.0) at
/// 4-8 kHz in white noise, 0.6 (0.7) and 0.5 dB (0.7) in fan noise. Pauses are
/// cut by exactly ReductionDb and the residual's spectral kurtosis matches the
/// input noise (log kurtosis ratio 0.0), as before; in washing machine noise,
/// which is not steady, some knocks get through (17.5 dB on average). Noise that
/// gets louder is cut again after 0.5 s at +6 dB, 1.2 s at +10 dB and 5.5 s at
/// +20 dB or more (6 to 10 s).
/// </summary>
public class NoiseSuppressionSampleProvider : ISampleProvider
{
    private const int FftSize = 512;
    private const int FftM = 9;          // 2^9 = 512
    private const int Hop = FftSize / 2;
    private const int Bins = FftSize / 2 + 1;

    private readonly ISampleProvider source;
    private readonly int channels;
    private readonly float[] window = new float[FftSize];
    private readonly float fftScale;     // measured once — makes us independent of the library's scaling convention

    // Weight of the previous frame's speech estimate in the a-priori SNR.
    // 0.98 is the classic value; lower values let musical noise back in.
    private const float DecisionDirected = 0.98f;

    // Pause detection. The first frames after switching on are taken as noise.
    // One frame just over the threshold may be a coincidence (noise that is not
    // quite steady); two in a row or a clear one are speech. After speech it
    // takes 8 quiet frames (~40 ms) until there is a pause, so the dips between
    // syllables are none.
    private const int WarmupFrames = 16;

    // A microphone that sent only zeros for this long (muted, or with a gate of
    // its own) is taken to come back with a voice. Its first frames are then no
    // measure of the noise. Half a second later the lowest level says more: that
    // of steady noise is 3 to 6 dB below its mean.
    private const int MutedFrames = 94;              // 0.5 s
    private const int OnsetFrames = 10;
    private const float MinimumToMean = 2f;
    private const int FirstBin = 1, LastBin = 106;   // 94 Hz to 9.9 kHz
    private const float SpeechThreshold = 1.0f;
    private const float ClearSpeechThreshold = 1.6f;
    private const int HangFrames = 8;

    // Noise estimate. In pauses it follows the spectrum with a time constant of
    // 70 ms, one frame counting for at most 4x the estimate. In speech a bin
    // follows only as far as it probably holds no speech, given its power, that
    // speech would be 15 dB over the noise, and that 80% of the bins of such a
    // frame hold speech. (The paper says 50%, having no pause detector; that
    // learned soft parts of the voice as noise and cost them 1 to 3 dB more.)
    private const float SpeechSnr = 31.6f;            // 15 dB
    private const float NoiseShareInSpeech = 0.25f; // odds: no speech to speech
    private const float NoiseUpdateCap = 4f;
    private static readonly float NoiseSmoothing = MathF.Pow(0.8f, 1f / 3f); // 0.8 per 16 ms

    // A bin that has been 3 dB over the estimate for 5 s without a dip holds a
    // new noise (a fan that was switched on), not a voice.
    private const int MinimumBlocks = 10;
    private const int MinimumBlockFrames = 94;       // 0.5 s
    private const float MinimumSmoothing = 0.8f;
    private const float NewNoiseRatio = 2f;

    /// <summary>What is known about one channel.</summary>
    private sealed class ChannelState
    {
        public readonly float[] History = new float[FftSize];  // last FftSize input samples
        public readonly float[] Overlap = new float[FftSize];  // overlap-add accumulator
        public readonly float[] Noise = new float[Bins];       // noise power estimate
        public readonly float[] PreviousSpeech = new float[Bins]; // previous frame's speech amplitude estimate
        public readonly float[] Smoothed = new float[Bins];
        public readonly float[] BlockMinimum = new float[Bins];
        public readonly float[][] Minima = new float[MinimumBlocks][];
        public int SilentFrames;  // of digital silence before the first sound
        public bool NoiseUnknown; // so far everything passes
        public int Frames;        // seen since the start, up to the end of the warm-up
        public int SpeechFrames;  // in a row
        public int Hang;
        public int BlockFrames;
        public int BlockIndex;

        public ChannelState()
        {
            for (int i = 0; i < MinimumBlocks; i++) Minima[i] = new float[Bins];
            Reset();
        }

        public void Reset()
        {
            Array.Clear(History);
            Array.Clear(Overlap);
            Array.Clear(Noise);
            Array.Clear(PreviousSpeech);
            Array.Fill(BlockMinimum, float.MaxValue);
            foreach (var m in Minima) Array.Fill(m, float.MaxValue);
            NoiseUnknown = false;
            SilentFrames = Frames = SpeechFrames = Hang = BlockFrames = BlockIndex = 0;
        }
    }

    private readonly ChannelState[] states;
    private bool wasEnabled;

    private readonly Complex[] fft = new Complex[FftSize];
    private readonly float[] power = new float[Bins];
    private readonly float[] hopIn;      // interleaved staging buffer
    private readonly float[] outQueue;   // interleaved processed samples ready to hand out
    private int queueCount;
    private int queueRead;

    public bool Enabled { get; set; }

    /// <summary>How hard residual noise is pushed down (gain floor), 6–30 dB.</summary>
    public float ReductionDb { get; set; } = 18f;

    public WaveFormat WaveFormat => source.WaveFormat;

    public NoiseSuppressionSampleProvider(ISampleProvider source)
    {
        this.source = source;
        channels = source.WaveFormat.Channels;

        for (int i = 0; i < FftSize; i++)
            window[i] = MathF.Sqrt(0.5f - 0.5f * MathF.Cos(2f * MathF.PI * i / FftSize));

        states = new ChannelState[channels];
        for (int ch = 0; ch < channels; ch++) states[ch] = new ChannelState();

        hopIn = new float[Hop * channels];
        outQueue = new float[Hop * channels * 4];

        fftScale = MeasureRoundTripScale();
    }

    /// <summary>Forgets everything learned, so a re-enable starts clean instead of replaying stale audio.</summary>
    private void ResetState()
    {
        foreach (var state in states) state.Reset();
        queueCount = 0;
        queueRead = 0;
    }

    /// <summary>
    /// Runs an impulse through FFT+IFFT to find the library's round-trip scale
    /// factor, so reconstruction is exact whatever convention NAudio uses.
    /// </summary>
    private static float MeasureRoundTripScale()
    {
        var buf = new Complex[FftSize];
        buf[0].X = 1f;
        FastFourierTransform.FFT(true, FftM, buf);
        FastFourierTransform.FFT(false, FftM, buf);
        float roundTrip = buf[0].X;
        return roundTrip > 1e-12f ? 1f / roundTrip : 1f;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (!Enabled)
        {
            wasEnabled = false;
            return source.Read(buffer, offset, count);
        }
        if (!wasEnabled)
        {
            ResetState();
            wasEnabled = true;
        }

        int written = 0;
        while (written < count)
        {
            if (queueCount > 0)
            {
                int n = Math.Min(queueCount, count - written);
                for (int i = 0; i < n; i++)
                    buffer[offset + written + i] = outQueue[(queueRead + i) % outQueue.Length];
                queueRead = (queueRead + n) % outQueue.Length;
                queueCount -= n;
                written += n;
                continue;
            }

            int need = Hop * channels;
            int got = ReadFull(hopIn, need);
            if (got == 0) break;
            for (int i = got; i < need; i++) hopIn[i] = 0f;
            ProcessHop();
        }
        return written;
    }

    private int ReadFull(float[] dest, int need)
    {
        int total = 0;
        while (total < need)
        {
            int n = source.Read(dest, total, need - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private void ProcessHop()
    {
        float floorGain = MathF.Pow(10f, -ReductionDb / 20f);
        for (int ch = 0; ch < channels; ch++) ProcessChannel(states[ch], ch, floorGain);

        // the first Hop samples of each accumulator are now complete — emit
        // them interleaved, then slide the accumulators forward
        for (int i = 0; i < Hop; i++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                int w = (queueRead + queueCount) % outQueue.Length;
                outQueue[w] = states[ch].Overlap[i];
                queueCount++;
            }
        }
        foreach (var state in states)
        {
            Array.Copy(state.Overlap, Hop, state.Overlap, 0, FftSize - Hop);
            Array.Clear(state.Overlap, FftSize - Hop, Hop);
        }
    }

    private void ProcessChannel(ChannelState s, int ch, float floorGain)
    {
        // slide the analysis window forward by one hop
        Array.Copy(s.History, Hop, s.History, 0, FftSize - Hop);
        for (int i = 0; i < Hop; i++)
            s.History[FftSize - Hop + i] = hopIn[i * channels + ch];

        for (int i = 0; i < FftSize; i++)
        {
            fft[i].X = s.History[i] * window[i];
            fft[i].Y = 0f;
        }
        FastFourierTransform.FFT(true, FftM, fft);

        float total = 0f;
        for (int b = 0; b < Bins; b++)
        {
            power[b] = fft[b].X * fft[b].X + fft[b].Y * fft[b].Y;
            total += power[b];
        }
        if (!(total >= 1e-20f && total < 1e10f))
        {
            // Digital silence (a device starting up, a muted microphone) says
            // nothing about the noise and leaves nothing to suppress. Neither
            // does a frame with a NaN in it, which would stay in the estimate.
            Array.Clear(s.PreviousSpeech);
            if (s.Frames == 0) s.SilentFrames++;
            return;
        }

        bool pause = UpdateNoise(s);
        for (int b = 0; b < Bins; b++)
        {
            // a-posteriori SNR of this frame, and the a-priori SNR blended
            // with the previous frame's speech estimate (decision-directed)
            float noise = MathF.Max(s.Noise[b], 1e-20f);
            float post = MathF.Min(power[b] / noise, 1e4f);
            float prior = DecisionDirected * s.PreviousSpeech[b] * s.PreviousSpeech[b] / noise
                        + (1f - DecisionDirected) * MathF.Max(post - 1f, 0f);
            prior = MathF.Min(prior, 1e8f); // keeps the ratio finite
            float g = MathF.Max(prior / (1f + prior), floorGain);
            s.PreviousSpeech[b] = g * MathF.Sqrt(power[b]);

            // Pauses: the floor for every bin, so nothing flickers in them.
            if (pause) g = floorGain;

            fft[b].X *= g;
            fft[b].Y *= g;
            if (b > 0 && b < FftSize - b)
            {
                fft[FftSize - b].X *= g;
                fft[FftSize - b].Y *= g;
            }
        }

        FastFourierTransform.FFT(false, FftM, fft);
        for (int i = 0; i < FftSize; i++)
            s.Overlap[i] += fft[i].X * fftScale * window[i];
    }

    /// <summary>Learns from the frame in <see cref="power"/>. True when it is a pause.</summary>
    private bool UpdateNoise(ChannelState s)
    {
        var noise = s.Noise;
        if (s.Frames == 0 && s.SilentFrames >= MutedFrames)
        {
            s.Frames = WarmupFrames;
            s.NoiseUnknown = true;
            power.CopyTo(s.Smoothed, 0);
        }
        if (s.Frames < WarmupFrames)
        {
            s.Frames++;
            for (int b = 0; b < Bins; b++)
            {
                noise[b] += (power[b] - noise[b]) / s.Frames;
                s.Smoothed[b] = noise[b];
            }
            return true;
        }

        float ratios = 0f, distance = 0f;
        for (int b = FirstBin; b <= LastBin; b++)
        {
            float g = MathF.Max(power[b] / MathF.Max(noise[b], 1e-20f), 1e-6f);
            ratios += g;
            distance += g - MathF.Log(g) - 1f;
        }
        const int count = LastBin - FirstBin + 1;
        distance /= count;
        if (distance < SpeechThreshold || ratios < count) // like the noise, or quieter
        {
            s.SpeechFrames = 0;
            if (s.Hang > 0) s.Hang--;
        }
        else if (++s.SpeechFrames >= 2 || distance > ClearSpeechThreshold)
        {
            s.Hang = HangFrames;
        }
        bool pause = s.Hang == 0;

        if (pause)
        {
            for (int b = 0; b < Bins; b++)
                noise[b] = NoiseSmoothing * noise[b] + (1f - NoiseSmoothing) * MathF.Min(power[b], NoiseUpdateCap * noise[b]);
        }
        else
        {
            const float scale = NoiseShareInSpeech * (1f + SpeechSnr), slope = SpeechSnr / (1f + SpeechSnr);
            for (int b = 0; b < Bins; b++)
            {
                float g = MathF.Min(power[b] / MathF.Max(noise[b], 1e-20f), 80f);
                float noSpeech = 1f - 1f / (1f + scale * MathF.Exp(-g * slope));
                noise[b] += (1f - NoiseSmoothing) * noSpeech * (power[b] - noise[b]);
            }
        }
        FollowMinimum(s);
        return pause;
    }

    private void FollowMinimum(ChannelState s)
    {
        for (int b = 0; b < Bins; b++)
        {
            s.Smoothed[b] = MinimumSmoothing * s.Smoothed[b] + (1f - MinimumSmoothing) * power[b];
            // The onset after a silence is lower than what follows and no measure.
            if (!s.NoiseUnknown || s.BlockFrames >= OnsetFrames) s.BlockMinimum[b] = MathF.Min(s.BlockMinimum[b], s.Smoothed[b]);
        }
        if (++s.BlockFrames < MinimumBlockFrames) return;

        s.BlockFrames = 0;
        Array.Copy(s.BlockMinimum, s.Minima[s.BlockIndex], Bins);
        s.BlockIndex = (s.BlockIndex + 1) % MinimumBlocks;
        Array.Fill(s.BlockMinimum, float.MaxValue);
        for (int b = 0; b < Bins; b++)
        {
            float lowest = float.MaxValue;
            foreach (var m in s.Minima) lowest = MathF.Min(lowest, m[b]);
            if (s.NoiseUnknown) s.Noise[b] = MinimumToMean * lowest;
            else if (lowest < float.MaxValue && lowest > NewNoiseRatio * s.Noise[b]) s.Noise[b] = lowest;
        }
        s.NoiseUnknown = false;
    }
}
