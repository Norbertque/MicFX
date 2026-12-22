using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Reads a capture buffer on the clock of the output device. The microphone and
/// the output run on independent clocks, typically 10 to 200 ppm apart. Left
/// alone, a slow microphone leaves a hole every few minutes and a fast one
/// lets the delay grow until something has to be cut out. (Up to 1.13.0, in ten
/// simulated minutes: 12 holes of 10 ms at -200 ppm, 3 at -50 ppm, and a buffer
/// that grew to 120 ms at +200 ppm. Now: none, and at most 40 ms.)
///
/// This provider converts to the output rate with a ratio it steers by up to
/// 0.1% (1.7 cents), so that the buffer neither fills nor drains. What it steers
/// is the lowest fill of the last second, taken right after each read: both
/// sides work in chunks of about 10 ms with some jitter, so a single reading
/// can be off by a chunk, but the lowest one is the margin that is left before
/// a hole. It drops or rises by a whole chunk when the chunks of the two clocks
/// have slid past each other (every 50 s at 200 ppm), so it is held one read
/// above the target, and the steering is gentle within that range. "One read" is
/// what the device asks for: when stages in between split that into smaller
/// reads, <see cref="BeginBlock"/> has to tell.
///
/// What steering cannot handle is done without a click:
/// <list type="bullet">
/// <item>Start: silence until there is enough; anything recorded before that is dropped.</item>
/// <item>Buffer empty: the last 5 ms are played backwards and faded out, then
/// silence until there is enough again, then a 5 ms fade in. If this happens
/// twice within ten minutes, the target goes up by as much as the input was late
/// and 10 ms (at most 30 ms in all), so it does not go on for the whole session.</item>
/// <item>More than 25 ms too much (the output stalled): the surplus is skipped with a 10 ms crossfade.</item>
/// </list>
/// Read always returns the requested count and costs next to nothing while
/// there is no input (microphone unplugged).
/// </summary>
public sealed class BufferedResamplingSampleProvider : ISampleProvider
{
    private const double MaxAdjustment = 0.001;
    private const double CalmGain = 0.02;      // per second, for errors that chunk timing explains: 20 ppm per ms
    private const double FirmGain = 0.2;       // per second, for what goes beyond that
    private const double LearningGain = 1e-4;  // per second squared: settles on the clock difference in some minutes
    private const int WindowsPerSecond = 4;
    private const int ChunkFrames = 1024;
    private const float FadeMs = 5f;
    private const float SkipFadeMs = 10f;
    private const int BacklogMs = 25;
    private const int TargetSpareMs = 10;     // how late the input was is only known to one read
    private const int MaxTargetRaiseMs = 30;
    private const int RepeatSeconds = 600;
    private const float MinSlideMs = 10f;      // capture packets are this long, however small the reads are
    private const int StallMs = 150;           // a gap longer than this is no jitter; a larger target would not have helped

    private readonly BufferedWaveProvider buffer;
    private readonly ISampleProvider reader;
    private readonly SincResampler resampler;
    private readonly int channels;
    private readonly int inputRate;
    private readonly int outputRate;
    private readonly int maxTarget;
    private readonly int backlog;
    private readonly int skipFade;             // input frames
    private readonly float[] fadeCurve;        // 0 to 1, one value per output frame
    private readonly float[] recent;           // the last output, for the fade out
    private readonly float[] input;
    private readonly float[] skipFrom;
    private readonly int[] windowMins = new int[WindowsPerSecond];

    private int target;                        // input frames
    private int slide;                         // input frames: how far the lowest fill can jump (one read)
    private bool playing;
    private int fadeIn;                        // position in the fade curve
    private int fadeOutLeft;
    private long clock;                        // output frames since the start
    private int blockLeft;                     // output frames the device still wants in this block
    private long ranDryAt = long.MinValue;
    private long late;                         // output frames from there until the input went on
    private long lastJitterUnderrun = long.MinValue / 2;
    private int windowMin = int.MaxValue;
    private int windowFrames;
    private int windowCount;                   // complete windows since playback (re)started
    private int skip;                          // input frames to leave out
    private double learned;                    // the clock difference
    private double adjustmentGoal;
    private double adjustment;

    public WaveFormat WaveFormat { get; }

    /// <summary>Times the buffer ran empty while playing.</summary>
    public int Underruns { get; private set; }

    /// <summary>Times a surplus was skipped.</summary>
    public int Corrections { get; private set; }

    /// <summary>The margin being steered to, in ms. Larger than asked for after repeated underruns.</summary>
    public double TargetMs => target * 1000.0 / inputRate;

    /// <summary>Lowest fill right after a read during the last second, in ms.</summary>
    public double LowestFillMs { get; private set; }

    /// <summary>How much faster than nominal the input is being played, in parts per million.</summary>
    public double AdjustmentPpm => adjustment * 1e6;

    /// <summary>What the converter itself adds to the delay, in ms (0.7 at 44.1 or 48 kHz).</summary>
    public double ConverterLatencyMs => resampler.LookaheadFrames * 1000.0 / inputRate;

    /// <param name="buffer">Filled by the capture thread.</param>
    /// <param name="targetMs">
    /// How much should still be buffered right after a read at the worst
    /// moment, which is how late a chunk may come before there is a hole. Right
    /// after an average read there is about one read (10 ms) more than this.
    /// </param>
    public BufferedResamplingSampleProvider(BufferedWaveProvider buffer, int targetRate, int targetMs)
    {
        this.buffer = buffer;
        reader = buffer.ToSampleProvider();
        channels = buffer.WaveFormat.Channels;
        inputRate = buffer.WaveFormat.SampleRate;
        outputRate = targetRate;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(targetRate, channels);
        target = InputFrames(targetMs);
        maxTarget = InputFrames(targetMs + MaxTargetRaiseMs);
        backlog = InputFrames(BacklogMs);
        skipFade = InputFrames(SkipFadeMs);
        resampler = new SincResampler(inputRate, targetRate, channels, Math.Max(ChunkFrames, skipFade));
        fadeCurve = new float[(int)(FadeMs * targetRate / 1000)];
        for (int i = 0; i < fadeCurve.Length; i++)
            fadeCurve[i] = 0.5f - 0.5f * MathF.Cos(MathF.PI * (i + 0.5f) / fadeCurve.Length);
        recent = new float[fadeCurve.Length * channels];
        input = new float[Math.Max(ChunkFrames, skipFade) * channels];
        skipFrom = new float[skipFade * channels];

        // The converter from the capture format grows its byte buffer on the
        // first large read; have that done here rather than on the audio thread.
        // What this takes from the buffer is older than the start anyway.
        reader.Read(input, 0, input.Length);
    }

    private int InputFrames(float ms) => (int)(ms * inputRate / 1000);

    private int Available() => buffer.BufferedBytes / buffer.WaveFormat.BlockAlign;

    /// <summary>
    /// Says that the output device now wants this many frames, which will arrive
    /// here as several reads. The first block after the output opens can be five
    /// times as long as the others: whether there is enough to start playing is
    /// decided by what is left of the block, not by the size of one read.
    /// Without this call every read counts as a block. Same thread as Read.
    /// </summary>
    public void BeginBlock(int frames)
    {
        blockLeft = frames;
        SetSlide(frames);
    }

    private void SetSlide(int frames) =>
        slide = (int)(Math.Clamp((double)frames / outputRate, MinSlideMs / 1000, 0.02) * inputRate);

    public int Read(float[] output, int offset, int count)
    {
        int frames = count / channels;
        if (blockLeft < frames)
        {
            // Not announced, or a stage in between reads in steps of its own.
            if (blockLeft == 0) SetSlide(frames);
            blockLeft = frames;
        }
        if (!playing && late == 0 && ranDryAt != long.MinValue && Available() > 0) late = clock - ranDryAt;
        var rest = output.AsSpan(offset, count);
        if (fadeOutLeft > 0) rest = rest[FadeOut(rest)..];
        if (!playing && rest.Length >= channels) playing = TryStart(blockLeft - (count - rest.Length) / channels);
        if (playing)
        {
            rest = rest[Play(rest)..];
            if (rest.Length >= channels)
            {
                Underruns++;
                playing = false;
                ranDryAt = clock;
                late = 0;
                fadeOutLeft = fadeCurve.Length;
                rest = rest[FadeOut(rest)..];
            }
            else
            {
                Steer(frames);
            }
        }
        rest.Clear();
        clock += frames;
        blockLeft -= frames;
        return count;
    }

    /// <summary>Starts playing when the block about to be read leaves enough in the buffer.</summary>
    private bool TryStart(int frames)
    {
        // Counted without the resampler's state, which is reset only when it starts.
        int surplus = Available() - target - slide - resampler.LookaheadFrames - (int)((long)frames * inputRate / outputRate) - 2;
        if (surplus < 0) return false;

        resampler.Reset();
        Drop(surplus); // from before the output was running, or from a stall
        fadeIn = 0;
        windowMin = int.MaxValue;
        windowFrames = windowCount = skip = 0;

        if (ranDryAt != long.MinValue && clock - ranDryAt < (long)StallMs * outputRate / 1000)
        {
            if (clock - lastJitterUnderrun < (long)RepeatSeconds * outputRate)
                target = Math.Min(maxTarget, target + (int)(late * inputRate / outputRate) + InputFrames(TargetSpareMs));
            lastJitterUnderrun = clock;
        }
        return true;
    }

    /// <summary>Plays as much as the buffer holds. Returns samples written.</summary>
    private int Play(Span<float> output)
    {
        int frames = output.Length / channels;
        int needed = resampler.FramesNeeded(frames);
        if (skip > 0 && Available() >= skip + skipFade + target) needed -= SkipAhead();
        int made = 0;
        while (true)
        {
            int n = Math.Min(Math.Min(needed, ChunkFrames), Available());
            if (n > 0)
            {
                n = reader.Read(input, 0, n * channels) / channels;
                resampler.Write(input.AsSpan(0, n * channels));
                needed -= n;
            }
            made += resampler.Read(output.Slice(made * channels, (frames - made) * channels));
            if (made == frames || n <= 0) break;
        }

        var played = output[..(made * channels)];
        for (int i = 0; i < made && fadeIn < fadeCurve.Length; i++, fadeIn++)
            for (int c = 0; c < channels; c++) played[i * channels + c] *= fadeCurve[fadeIn];
        Remember(played);
        return played.Length;
    }

    private void Remember(ReadOnlySpan<float> played)
    {
        if (played.Length >= recent.Length)
        {
            played[^recent.Length..].CopyTo(recent);
            return;
        }
        recent.AsSpan(played.Length).CopyTo(recent);
        played.CopyTo(recent.AsSpan(recent.Length - played.Length));
    }

    /// <summary>
    /// The last output backwards, fading to zero: it carries on from the last
    /// sample without a step and sounds like the voice it follows.
    /// </summary>
    private int FadeOut(Span<float> output)
    {
        int n = Math.Min(fadeOutLeft, output.Length / channels);
        for (int i = 0; i < n; i++, fadeOutLeft--)
            for (int c = 0; c < channels; c++)
                output[i * channels + c] = recent[(fadeOutLeft - 1) * channels + c] * fadeCurve[fadeOutLeft - 1];
        return n * channels;
    }

    /// <summary>Leaves out <see cref="skip"/> frames of input, crossfading over the gap. Returns frames written.</summary>
    private int SkipAhead()
    {
        reader.Read(skipFrom, 0, skipFrom.Length);
        Drop(skip - skipFade);
        reader.Read(input, 0, skipFrom.Length);
        for (int i = 0; i < skipFade; i++)
        {
            float share = (i + 0.5f) / skipFade;
            for (int c = i * channels; c < (i + 1) * channels; c++)
                input[c] = skipFrom[c] + (input[c] - skipFrom[c]) * share;
        }
        resampler.Write(input.AsSpan(0, skipFrom.Length));
        skip = 0;
        Corrections++;
        return skipFade;
    }

    private void Drop(int frames)
    {
        while (frames > 0)
        {
            int n = reader.Read(input, 0, Math.Min(frames, ChunkFrames) * channels) / channels;
            if (n == 0) break;
            frames -= n;
        }
    }

    /// <summary>Follows the lowest fill and sets the conversion ratio by it.</summary>
    private void Steer(int frames)
    {
        windowMin = Math.Min(windowMin, Available());
        windowFrames += frames;
        adjustment += (adjustmentGoal - adjustment) * 0.05; // no sudden change of pitch, however small
        resampler.RateAdjustment = adjustment;
        if (windowFrames < outputRate / WindowsPerSecond) return;

        double seconds = (double)windowFrames / outputRate;
        windowMins[windowCount % WindowsPerSecond] = windowMin;
        windowCount++;
        windowMin = int.MaxValue;
        windowFrames = 0;

        int lowest = int.MaxValue;
        for (int i = 0; i < Math.Min(windowCount, WindowsPerSecond); i++) lowest = Math.Min(lowest, windowMins[i]);
        LowestFillMs = lowest * 1000.0 / inputRate;

        int surplus = lowest - target - slide;
        if (windowCount >= WindowsPerSecond && surplus > backlog)
        {
            skip = surplus;
            windowCount = 0; // measure anew
            return;
        }

        double error = (double)surplus / inputRate;
        double range = (double)slide / inputRate;
        double inRange = Math.Clamp(error, -range, range);
        learned = Math.Clamp(learned + LearningGain * inRange * seconds, -MaxAdjustment, MaxAdjustment);
        adjustmentGoal = Math.Clamp(CalmGain * inRange + FirmGain * (error - inRange) + learned, -MaxAdjustment, MaxAdjustment);
    }
}
