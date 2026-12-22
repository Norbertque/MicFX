using System.Runtime.InteropServices;

namespace MicFX.Audio;

/// <summary>
/// RNNoise v0.2 (xiph.org) through its C library. The library is built from
/// the pinned official release in CI and embedded; when it cannot be loaded,
/// <see cref="IsAvailable"/> is false and this class must not be constructed.
/// </summary>
public sealed class RnNoiseDenoiser : IFrameDenoiser
{
    private const int FrameSize = 480; // fixed by RNNoise: 10 ms at 48 kHz

    private static class Native
    {
        [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr rnnoise_create(IntPtr model);

        [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
        public static extern int rnnoise_init(IntPtr state, IntPtr model);

        [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
        public static extern void rnnoise_destroy(IntPtr state);

        [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
        public static extern float rnnoise_process_frame(IntPtr state, float[] output, float[] input);
    }

    private static bool? available;

    /// <summary>Why the library could not be used, when IsAvailable is false.</summary>
    public static string? UnavailableReason { get; private set; }

    /// <summary>True when the native rnnoise library loads and works.</summary>
    public static bool IsAvailable
    {
        get
        {
            if (available == null)
            {
                NativeLibraryLoader.EnsureRegistered();
                try
                {
                    var probe = Native.rnnoise_create(IntPtr.Zero);
                    if (probe == IntPtr.Zero) UnavailableReason = "rnnoise_create returned null";
                    else
                    {
                        if (Native.rnnoise_init(probe, IntPtr.Zero) != 0) UnavailableReason = "rnnoise_init failed";
                        Native.rnnoise_destroy(probe);
                    }
                    available = UnavailableReason == null;
                }
                catch (Exception ex)
                {
                    available = false;
                    UnavailableReason = NativeLibraryLoader.LoadError ?? ex.Message;
                }
            }
            return available.Value;
        }
    }

    // Only ever contended when the engine is torn down while a frame is being processed.
    private readonly object stateLock = new();
    private readonly float[] frameIn = new float[FrameSize];
    private readonly float[] frameOut = new float[FrameSize];
    private IntPtr state;

    /// <summary>
    /// Two frames: measured by cross-correlating RNNoise v0.2's output with
    /// its input on real speech.
    /// </summary>
    public int DelaySamples => 960;

    public RnNoiseDenoiser()
    {
        if (!IsAvailable) throw new InvalidOperationException($"RNNoise is not available: {UnavailableReason}");
        state = Native.rnnoise_create(IntPtr.Zero);
    }

    public void Reset()
    {
        lock (stateLock)
        {
            // Clears the existing state, so nothing is allocated on the audio thread.
            if (state != IntPtr.Zero) Native.rnnoise_init(state, IntPtr.Zero);
        }
    }

    public float Process(ReadOnlySpan<float> input, Span<float> output)
    {
        lock (stateLock)
        {
            if (state == IntPtr.Zero)
            {
                output[..FrameSize].Clear();
                return 0f;
            }
            // RNNoise expects float samples in the 16-bit range. Anything else than a number would stay in its state for good.
            for (int i = 0; i < FrameSize; i++) frameIn[i] = MathF.Abs(input[i]) < 1e6f ? input[i] * 32768f : 0f;
            float probability = Native.rnnoise_process_frame(state, frameOut, frameIn);
            for (int i = 0; i < FrameSize; i++) output[i] = frameOut[i] / 32768f;
            return probability;
        }
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (state != IntPtr.Zero) Native.rnnoise_destroy(state);
            state = IntPtr.Zero;
        }
    }
}
