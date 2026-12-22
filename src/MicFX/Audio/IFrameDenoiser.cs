namespace MicFX.Audio;

/// <summary>
/// A noise suppression model that works on 10 ms frames of mono audio at
/// 48 kHz. Process runs on the audio thread, so it must not allocate, wait or
/// throw; Reset is called there too.
/// </summary>
public interface IFrameDenoiser : IDisposable
{
    /// <summary>How far the output lags the input, in samples.</summary>
    int DelaySamples { get; }

    /// <summary>Forgets everything heard so far.</summary>
    void Reset();

    /// <summary>
    /// Takes 480 samples and writes the 480 that are <see cref="DelaySamples"/>
    /// older with the noise removed. Returns how sure the model is that
    /// someone is speaking, 0..1; the scale differs between models.
    /// </summary>
    float Process(ReadOnlySpan<float> input, Span<float> output);
}
