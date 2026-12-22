using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MicFX.Audio;

/// <summary>
/// A float array that starts on a 64-byte boundary, so that vector loads never
/// straddle two cache lines. Pinned, because the garbage collector would
/// otherwise move it off the boundary.
/// </summary>
internal sealed class AlignedBuffer
{
    private readonly float[] array;
    private readonly int start;

    public int Length { get; }

    public AlignedBuffer(int length)
    {
        Length = length;
        array = GC.AllocateArray<float>(length + 16, pinned: true);
        long misaligned = Marshal.UnsafeAddrOfPinnedArrayElement(array, 0).ToInt64() & 63;
        start = (int)((64 - misaligned) & 63) / sizeof(float);
    }

    public Span<float> Span => array.AsSpan(start, Length);

    /// <summary>Reference to one element, checked; the kernels go on from there unchecked.</summary>
    public ref float At(int index)
    {
        if ((uint)index >= (uint)Length) throw new ArgumentOutOfRangeException(nameof(index));
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(array), start + index);
    }
}

/// <summary>
/// The arithmetic of <see cref="DeepFilterNetwork"/>. All values are laid out
/// with the 64 channels next to each other, so every layer comes down to the
/// same few loops over whole vectors.
///
/// The matrix products, nearly all of the work, exist twice: for AVX2 with FMA
/// (any PC since 2013) and for whatever <see cref="Vector{T}"/> offers. Both
/// give the same result within rounding. The rest is cheap and only uses
/// Vector&lt;T&gt;. The callers pass references into buffers they sized
/// themselves; nothing here checks bounds.
///
/// AggressiveOptimization: the audio thread would otherwise start out in
/// unoptimised tier-0 code, several times slower than real time allows.
/// </summary>
internal static class DeepFilterNetKernels
{
    public static bool HasAvx2 => Avx2.IsSupported && Fma.IsSupported;

    // ---------- matrix products ----------

    /// <summary>
    /// y[r] += Σ w[c·rows + r]·x[c] for a matrix of <paramref name="cols"/>
    /// columns of 64, 32 or 16 rows, one column after the other in memory.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddMatVec(bool avx2, ref float w, ref float x, int cols, ref float y, int rows)
    {
        if (!avx2) AddMatVecPortable(ref w, ref x, cols, ref y, rows);
        else if (rows == 64) AddMatVec64(ref w, ref x, cols, ref y);
        else if (rows == 32) AddMatVec32(ref w, ref x, cols, ref y);
        else AddMatVec16(ref w, ref x, cols, ref y);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddMatVec64(ref float w, ref float x, int cols, ref float y)
    {
        // Eight sums: enough to keep both FMA units busy through their latency.
        var y0 = Vector256.LoadUnsafe(ref y);
        var y1 = Vector256.LoadUnsafe(ref y, 8);
        var y2 = Vector256.LoadUnsafe(ref y, 16);
        var y3 = Vector256.LoadUnsafe(ref y, 24);
        var y4 = Vector256.LoadUnsafe(ref y, 32);
        var y5 = Vector256.LoadUnsafe(ref y, 40);
        var y6 = Vector256.LoadUnsafe(ref y, 48);
        var y7 = Vector256.LoadUnsafe(ref y, 56);
        for (int c = 0; c < cols; c++)
        {
            var v = Vector256.Create(Unsafe.Add(ref x, c));
            y0 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w), y0);
            y1 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 8), y1);
            y2 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 16), y2);
            y3 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 24), y3);
            y4 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 32), y4);
            y5 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 40), y5);
            y6 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 48), y6);
            y7 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 56), y7);
            w = ref Unsafe.Add(ref w, 64);
        }
        y0.StoreUnsafe(ref y);
        y1.StoreUnsafe(ref y, 8);
        y2.StoreUnsafe(ref y, 16);
        y3.StoreUnsafe(ref y, 24);
        y4.StoreUnsafe(ref y, 32);
        y5.StoreUnsafe(ref y, 40);
        y6.StoreUnsafe(ref y, 48);
        y7.StoreUnsafe(ref y, 56);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddMatVec32(ref float w, ref float x, int cols, ref float y)
    {
        // Two columns at a time, each with its own sums, for the same reason.
        var a0 = Vector256.LoadUnsafe(ref y);
        var a1 = Vector256.LoadUnsafe(ref y, 8);
        var a2 = Vector256.LoadUnsafe(ref y, 16);
        var a3 = Vector256.LoadUnsafe(ref y, 24);
        Vector256<float> b0 = default, b1 = default, b2 = default, b3 = default;
        for (int c = 0; c < cols; c += 2)
        {
            var v = Vector256.Create(Unsafe.Add(ref x, c));
            var u = Vector256.Create(Unsafe.Add(ref x, c + 1));
            a0 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w), a0);
            a1 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 8), a1);
            a2 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 16), a2);
            a3 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 24), a3);
            b0 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 32), b0);
            b1 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 40), b1);
            b2 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 48), b2);
            b3 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 56), b3);
            w = ref Unsafe.Add(ref w, 64);
        }
        (a0 + b0).StoreUnsafe(ref y);
        (a1 + b1).StoreUnsafe(ref y, 8);
        (a2 + b2).StoreUnsafe(ref y, 16);
        (a3 + b3).StoreUnsafe(ref y, 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddMatVec16(ref float w, ref float x, int cols, ref float y)
    {
        var a0 = Vector256.LoadUnsafe(ref y);
        var a1 = Vector256.LoadUnsafe(ref y, 8);
        Vector256<float> b0 = default, b1 = default;
        for (int c = 0; c < cols; c += 2)
        {
            var v = Vector256.Create(Unsafe.Add(ref x, c));
            var u = Vector256.Create(Unsafe.Add(ref x, c + 1));
            a0 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w), a0);
            a1 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 8), a1);
            b0 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 16), b0);
            b1 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 24), b1);
            w = ref Unsafe.Add(ref w, 32);
        }
        (a0 + b0).StoreUnsafe(ref y);
        (a1 + b1).StoreUnsafe(ref y, 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddMatVecPortable(ref float w, ref float x, int cols, ref float y, int rows)
    {
        // Four vectors of rows per pass where they fit (16 rows with SSE or NEON), then one.
        int n = Vector<float>.Count, r = 0;
        for (; r + 4 * n <= rows; r += 4 * n)
        {
            ref float column = ref Unsafe.Add(ref w, r);
            ref float sum = ref Unsafe.Add(ref y, r);
            var y0 = Vector.LoadUnsafe(ref sum);
            var y1 = Vector.LoadUnsafe(ref sum, (nuint)n);
            var y2 = Vector.LoadUnsafe(ref sum, (nuint)(2 * n));
            var y3 = Vector.LoadUnsafe(ref sum, (nuint)(3 * n));
            for (int c = 0; c < cols; c++)
            {
                var v = new Vector<float>(Unsafe.Add(ref x, c));
                y0 += v * Vector.LoadUnsafe(ref column);
                y1 += v * Vector.LoadUnsafe(ref column, (nuint)n);
                y2 += v * Vector.LoadUnsafe(ref column, (nuint)(2 * n));
                y3 += v * Vector.LoadUnsafe(ref column, (nuint)(3 * n));
                column = ref Unsafe.Add(ref column, rows);
            }
            y0.StoreUnsafe(ref sum);
            y1.StoreUnsafe(ref sum, (nuint)n);
            y2.StoreUnsafe(ref sum, (nuint)(2 * n));
            y3.StoreUnsafe(ref sum, (nuint)(3 * n));
        }
        for (; r < rows; r += n)
        {
            ref float column = ref Unsafe.Add(ref w, r);
            var sum = Vector.LoadUnsafe(ref y, (nuint)r);
            for (int c = 0; c < cols; c++)
            {
                sum += new Vector<float>(Unsafe.Add(ref x, c)) * Vector.LoadUnsafe(ref column);
                column = ref Unsafe.Add(ref column, rows);
            }
            sum.StoreUnsafe(ref y, (nuint)r);
        }
    }

    /// <summary>
    /// The convolution over time of the deep filter's skip path, for one
    /// frequency. A frame's 2 x 32 channels contribute to the outputs of this
    /// and the next four frames (5 values per group and frame); keeping those
    /// partial sums instead of the last frames' channels means that each
    /// channel is read once. <paramref name="sums"/> holds 2 x 40 values, of
    /// which the first 25 of each half are in use and the last 8 stay zero, so
    /// that loading 5 further on moves everything up by one frame.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddFrameToSums(bool avx2, ref float w, ref float x, ref float sums)
    {
        if (avx2)
        {
            AddFrameToSumsAvx2(ref w, ref x, ref sums);
            return;
        }
        AddFrameToSumsPortable(ref w, ref x, ref sums);
        AddFrameToSumsPortable(ref Unsafe.Add(ref w, 32 * 32), ref Unsafe.Add(ref x, 32), ref Unsafe.Add(ref sums, 40));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddFrameToSumsAvx2(ref float w, ref float x, ref float sums)
    {
        var a0 = Vector256.LoadUnsafe(ref sums, 5);
        var a1 = Vector256.LoadUnsafe(ref sums, 13);
        var a2 = Vector256.LoadUnsafe(ref sums, 21);
        var a3 = Vector256.LoadUnsafe(ref sums, 29);
        var b0 = Vector256.LoadUnsafe(ref sums, 45);
        var b1 = Vector256.LoadUnsafe(ref sums, 53);
        var b2 = Vector256.LoadUnsafe(ref sums, 61);
        var b3 = Vector256.LoadUnsafe(ref sums, 69);
        for (int c = 0; c < 32; c++)
        {
            var v = Vector256.Create(Unsafe.Add(ref x, c));
            var u = Vector256.Create(Unsafe.Add(ref x, c + 32));
            a0 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w), a0);
            a1 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 8), a1);
            a2 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 16), a2);
            a3 = Fma.MultiplyAdd(v, Vector256.LoadUnsafe(ref w, 24), a3);
            b0 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 1024), b0);
            b1 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 1032), b1);
            b2 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 1040), b2);
            b3 = Fma.MultiplyAdd(u, Vector256.LoadUnsafe(ref w, 1048), b3);
            w = ref Unsafe.Add(ref w, 32);
        }
        a0.StoreUnsafe(ref sums);
        a1.StoreUnsafe(ref sums, 8);
        a2.StoreUnsafe(ref sums, 16);
        a3.StoreUnsafe(ref sums, 24);
        b0.StoreUnsafe(ref sums, 40);
        b1.StoreUnsafe(ref sums, 48);
        b2.StoreUnsafe(ref sums, 56);
        b3.StoreUnsafe(ref sums, 64);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddFrameToSumsPortable(ref float w, ref float x, ref float sums)
    {
        for (int k = 0; k < 32; k++) Unsafe.Add(ref sums, k) = Unsafe.Add(ref sums, k + 5);
        AddMatVecPortable(ref w, ref x, 32, ref sums, 32);
    }

    // ---------- the cheap layers ----------

    /// <summary>
    /// y = Σ w[k]·x[k] over three neighbouring bins in each of three frames
    /// (<paramref name="stride"/> apart), for 32 of the 64 rows in w.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Convolve3x3(ref float w, ref float x, int stride, ref float y)
    {
        ref float x1 = ref Unsafe.Add(ref x, stride);
        ref float x2 = ref Unsafe.Add(ref x, 2 * stride);
        var a0 = new Vector<float>(x);
        var a1 = new Vector<float>(Unsafe.Add(ref x, 1));
        var a2 = new Vector<float>(Unsafe.Add(ref x, 2));
        var b0 = new Vector<float>(x1);
        var b1 = new Vector<float>(Unsafe.Add(ref x1, 1));
        var b2 = new Vector<float>(Unsafe.Add(ref x1, 2));
        var c0 = new Vector<float>(x2);
        var c1 = new Vector<float>(Unsafe.Add(ref x2, 1));
        var c2 = new Vector<float>(Unsafe.Add(ref x2, 2));
        for (int i = 0; i < 32; i += Vector<float>.Count)
        {
            ref float column = ref Unsafe.Add(ref w, i);
            var sum = a0 * Vector.LoadUnsafe(ref column)
                + a1 * Vector.LoadUnsafe(ref column, 64)
                + a2 * Vector.LoadUnsafe(ref column, 128)
                + b0 * Vector.LoadUnsafe(ref column, 192)
                + b1 * Vector.LoadUnsafe(ref column, 256)
                + b2 * Vector.LoadUnsafe(ref column, 320)
                + c0 * Vector.LoadUnsafe(ref column, 384)
                + c1 * Vector.LoadUnsafe(ref column, 448)
                + c2 * Vector.LoadUnsafe(ref column, 512);
            sum.StoreUnsafe(ref y, (nuint)i);
        }
    }

    /// <summary>y = wa·a + wb·b + wc·c for one row of 64 channels: a depthwise convolution of width 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Blend3(ref float w, ref float a, ref float b, ref float c, ref float y)
    {
        for (int i = 0; i < 64; i += Vector<float>.Count)
        {
            var sum = Vector.LoadUnsafe(ref w, (nuint)i) * Vector.LoadUnsafe(ref a, (nuint)i)
                + Vector.LoadUnsafe(ref w, (nuint)(i + 64)) * Vector.LoadUnsafe(ref b, (nuint)i)
                + Vector.LoadUnsafe(ref w, (nuint)(i + 128)) * Vector.LoadUnsafe(ref c, (nuint)i);
            sum.StoreUnsafe(ref y, (nuint)i);
        }
    }

    /// <summary>y += max(0, x·w + b) for one row of 64 channels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AddScaledRelu(ref float x, ref float w, ref float b, ref float y)
    {
        for (int i = 0; i < 64; i += Vector<float>.Count)
        {
            var v = Vector.LoadUnsafe(ref x, (nuint)i) * Vector.LoadUnsafe(ref w, (nuint)i) + Vector.LoadUnsafe(ref b, (nuint)i);
            (Vector.LoadUnsafe(ref y, (nuint)i) + Vector.Max(v, Vector<float>.Zero)).StoreUnsafe(ref y, (nuint)i);
        }
    }

    /// <summary>x = max(0, x); n is a multiple of 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Relu(ref float x, int n)
    {
        for (int i = 0; i < n; i += Vector<float>.Count)
            Vector.Max(Vector.LoadUnsafe(ref x, (nuint)i), Vector<float>.Zero).StoreUnsafe(ref x, (nuint)i);
    }

    /// <summary>x += y; n is a multiple of 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Add(ref float x, ref float y, int n)
    {
        for (int i = 0; i < n; i += Vector<float>.Count)
            (Vector.LoadUnsafe(ref x, (nuint)i) + Vector.LoadUnsafe(ref y, (nuint)i)).StoreUnsafe(ref x, (nuint)i);
    }

    /// <summary>Σ x·y; n is a multiple of 64.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float Dot(ref float x, ref float y, int n)
    {
        int v = Vector<float>.Count;
        Vector<float> s0 = default, s1 = default, s2 = default, s3 = default;
        for (int i = 0; i < n; i += 4 * v)
        {
            s0 += Vector.LoadUnsafe(ref x, (nuint)i) * Vector.LoadUnsafe(ref y, (nuint)i);
            s1 += Vector.LoadUnsafe(ref x, (nuint)(i + v)) * Vector.LoadUnsafe(ref y, (nuint)(i + v));
            s2 += Vector.LoadUnsafe(ref x, (nuint)(i + 2 * v)) * Vector.LoadUnsafe(ref y, (nuint)(i + 2 * v));
            s3 += Vector.LoadUnsafe(ref x, (nuint)(i + 3 * v)) * Vector.LoadUnsafe(ref y, (nuint)(i + 3 * v));
        }
        return Vector.Sum(s0 + s1 + s2 + s3);
    }

    // ---------- GRU ----------

    /// <summary>x = 1/(1 + e^-x) in place; n is a multiple of 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Sigmoid(ref float x, int n)
    {
        for (int i = 0; i < n; i += Vector<float>.Count)
            Sigmoid(Vector.LoadUnsafe(ref x, (nuint)i)).StoreUnsafe(ref x, (nuint)i);
    }

    /// <summary>x = tanh x in place; n is a multiple of 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Tanh(ref float x, int n)
    {
        for (int i = 0; i < n; i += Vector<float>.Count)
            Tanh(Vector.LoadUnsafe(ref x, (nuint)i)).StoreUnsafe(ref x, (nuint)i);
    }

    /// <summary>y = b + r·y: the reset gate applied to the recurrent part of the candidate state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void GateRecurrent(ref float y, ref float r, ref float b, int n)
    {
        for (int i = 0; i < n; i += Vector<float>.Count)
            (Vector.LoadUnsafe(ref b, (nuint)i) + Vector.LoadUnsafe(ref r, (nuint)i) * Vector.LoadUnsafe(ref y, (nuint)i))
                .StoreUnsafe(ref y, (nuint)i);
    }

    /// <summary>h = tanh(c) + sigmoid(z)·(h - tanh(c)): the new state of a GRU.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void UpdateState(ref float h, ref float z, ref float c, int n)
    {
        for (int i = 0; i < n; i += Vector<float>.Count)
        {
            var candidate = Tanh(Vector.LoadUnsafe(ref c, (nuint)i));
            var keep = Sigmoid(Vector.LoadUnsafe(ref z, (nuint)i));
            (candidate + keep * (Vector.LoadUnsafe(ref h, (nuint)i) - candidate)).StoreUnsafe(ref h, (nuint)i);
        }
    }

    // Beyond ±18 the sigmoid is 0 or 1 to float precision; the limit also keeps
    // its smallest value far away from denormal numbers.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Sigmoid(Vector<float> x) =>
        Vector<float>.One / (Vector<float>.One + Exp(-Clamp(x, 18f)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Tanh(Vector<float> x)
    {
        var e = Exp(Clamp(x, 9f) * new Vector<float>(-2f));
        return (Vector<float>.One - e) / (Vector<float>.One + e);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Clamp(Vector<float> x, float limit) =>
        Vector.Min(Vector.Max(x, new Vector<float>(-limit)), new Vector<float>(limit));

    /// <summary>e^x for |x| up to 18: 2^n times the Taylor series of the rest (|r| ≤ ln2/2), within 2e-7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Exp(Vector<float> x)
    {
        var n = Vector.Floor(x * new Vector<float>(1.44269504f) + new Vector<float>(0.5f));
        var r = x - n * new Vector<float>(0.693359375f) + n * new Vector<float>(2.12194440e-4f); // ln 2 in two parts
        var p = new Vector<float>(1f / 720f);
        p = p * r + new Vector<float>(1f / 120f);
        p = p * r + new Vector<float>(1f / 24f);
        p = p * r + new Vector<float>(1f / 6f);
        p = p * r + new Vector<float>(0.5f);
        p = p * r + Vector<float>.One;
        p = p * r + Vector<float>.One;
        var exponent = Vector.ShiftLeft(Vector.ConvertToInt32(n) + new Vector<int>(127), 23);
        return p * Vector.AsVectorSingle(exponent);
    }
}
