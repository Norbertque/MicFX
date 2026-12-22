using NAudio.Wave;

namespace MicFX.Audio;

/// <summary>
/// Pass-through that keeps a rolling mono window of the most recent samples
/// so the UI can render a spectrum. The UI polls with CopyLatest.
///
/// There is no lock between the two: with one, the audio thread would have to
/// wait whenever Windows pauses the UI thread in the middle of a copy. The
/// price is that a copy can in theory be torn, its oldest samples already
/// overwritten by newer ones. The ring holds four windows, so that takes
/// 128 ms of new audio during a copy of a few microseconds, and all it would
/// do is make one frame of the spectrum bars slightly wrong, at the end of the
/// window that the Hann weighting fades out anyway. Each sample itself is read
/// and written whole.
/// </summary>
public class SpectrumTapSampleProvider : ISampleProvider
{
    public const int WindowSize = 2048;

    private readonly ISampleProvider source;
    private readonly int channels;
    private readonly float[] ring = new float[4 * WindowSize]; // a power of two, for the mask
    private int written; // samples so far, wrapping; moved by the audio thread after it wrote them

    public WaveFormat WaveFormat => source.WaveFormat;

    public SpectrumTapSampleProvider(ISampleProvider source)
    {
        this.source = source;
        channels = source.WaveFormat.Channels;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        int mask = ring.Length - 1;
        int pos = written;
        for (int i = 0; i + channels <= read; i += channels)
        {
            float mono = 0f;
            for (int ch = 0; ch < channels; ch++)
                mono += buffer[offset + i + ch];
            ring[pos++ & mask] = mono / channels;
        }
        Volatile.Write(ref written, pos);
        return read;
    }

    /// <summary>Copies the newest WindowSize samples, oldest first.</summary>
    public void CopyLatest(float[] dest)
    {
        int mask = ring.Length - 1;
        int start = Volatile.Read(ref written) - WindowSize;
        for (int i = 0; i < WindowSize; i++)
            dest[i] = ring[(start + i) & mask];
    }
}
