using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MicFX.Audio;

/// <summary>
/// Real FFT of 960 samples, the frame size of DeepFilterNet (NAudio's FFT only
/// does powers of two). The samples are packed into 480 complex values, which
/// go through a mixed-radix Stockham transform (4 x 4 x 5 x 3 x 2, so no
/// reordering pass) and are split into the 481 bins of the real spectrum.
///
/// Forward is the plain sum over x[n]·e^(-2πikn/960); inverse is not divided by
/// 960, so a round trip multiplies by 960. No allocations after construction.
/// </summary>
internal sealed class RealFft960
{
    public const int Size = 960;
    public const int Bins = Size / 2 + 1;
    private const int Half = Size / 2;

    private static readonly int[] Radices = { 4, 4, 5, 3, 2 };

    // Per stage: e^(-2πi·p·j/n) for p = 0..n/radix-1, j = 1..radix-1, re and im alternating.
    private readonly float[][] twiddles = new float[Radices.Length][];
    private readonly float[] splitRe = new float[Half + 1];
    private readonly float[] splitIm = new float[Half + 1];
    private float[] aRe = new float[Half], aIm = new float[Half];
    private float[] bRe = new float[Half], bIm = new float[Half];

    public RealFft960()
    {
        int n = Half;
        for (int stage = 0; stage < Radices.Length; stage++)
        {
            int radix = Radices[stage], m = n / radix;
            var w = new float[m * (radix - 1) * 2];
            for (int p = 0, i = 0; p < m; p++)
                for (int j = 1; j < radix; j++, i += 2)
                    (w[i], w[i + 1]) = Unit(-2 * Math.PI * p * j / n);
            twiddles[stage] = w;
            n = m;
        }
        for (int k = 0; k <= Half; k++)
            (splitRe[k], splitIm[k]) = Unit(-2 * Math.PI * k / Size);
    }

    private static (float Re, float Im) Unit(double angle) => ((float)Math.Cos(angle), (float)Math.Sin(angle));

    /// <summary>960 samples to 481 bins.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Forward(ReadOnlySpan<float> x, Span<float> re, Span<float> im)
    {
        x = x[..Size];
        re = re[..Bins];
        im = im[..Bins];
        for (int n = 0; n < Half; n++)
        {
            aRe[n] = x[2 * n];
            aIm[n] = x[2 * n + 1];
        }
        Transform();

        // Even samples have a Hermitian spectrum, odd ones an anti-Hermitian: separate and combine.
        re[0] = aRe[0] + aIm[0];
        im[0] = 0f;
        re[Half] = aRe[0] - aIm[0];
        im[Half] = 0f;
        for (int k = 1; k < Half; k++)
        {
            float zr = aRe[k], zi = aIm[k], cr = aRe[Half - k], ci = -aIm[Half - k];
            float er = 0.5f * (zr + cr), ei = 0.5f * (zi + ci);
            float or = 0.5f * (zi - ci), oi = -0.5f * (zr - cr);
            float wr = splitRe[k], wi = splitIm[k];
            re[k] = er + or * wr - oi * wi;
            im[k] = ei + or * wi + oi * wr;
        }
    }

    /// <summary>481 bins to 960 samples, times 960. The imaginary parts of the first and last bin are ignored.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Inverse(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> x)
    {
        re = re[..Bins];
        im = im[..Bins];
        x = x[..Size];
        // Swapping re and im before and after turns the forward transform into the inverse.
        aIm[0] = re[0] + re[Half];
        aRe[0] = re[0] - re[Half];
        for (int k = 1; k < Half; k++)
        {
            float xr = re[k], xi = im[k], cr = re[Half - k], ci = -im[Half - k];
            float dr = xr - cr, di = xi - ci;
            float wr = splitRe[k], wi = -splitIm[k];
            float or = dr * wr - di * wi, oi = dr * wi + di * wr;
            aIm[k] = xr + cr - oi;
            aRe[k] = xi + ci + or;
        }
        Transform();
        for (int n = 0; n < Half; n++)
        {
            x[2 * n] = aIm[n];
            x[2 * n + 1] = aRe[n];
        }
    }

    /// <summary>480-point complex transform of (aRe, aIm) in place, with b as scratch.</summary>
    private void Transform()
    {
        int n = Half, stride = 1;
        for (int stage = 0; stage < Radices.Length; stage++)
        {
            int radix = Radices[stage], m = n / radix;
            switch (radix)
            {
                case 2: Radix2(m, stride, twiddles[stage], aRe, aIm, bRe, bIm); break;
                case 3: Radix3(m, stride, twiddles[stage], aRe, aIm, bRe, bIm); break;
                case 4: Radix4(m, stride, twiddles[stage], aRe, aIm, bRe, bIm); break;
                default: Radix5(m, stride, twiddles[stage], aRe, aIm, bRe, bIm); break;
            }
            (aRe, bRe) = (bRe, aRe);
            (aIm, bIm) = (bIm, aIm);
            n = m;
            stride *= radix;
        }
    }

    // The butterflies skip the array bounds checks (they were four fifths of the
    // time): p < m and q < s keep every index below radix·m·s = 480.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref float At(float[] a, int i) => ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(a), i);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Radix2(int m, int s, float[] w, float[] xr, float[] xi, float[] yr, float[] yi)
    {
        for (int p = 0; p < m; p++)
        {
            float w1r = w[2 * p], w1i = w[2 * p + 1];
            int i0 = s * p, i1 = i0 + s * m, o0 = s * 2 * p, o1 = o0 + s;
            for (int q = 0; q < s; q++)
            {
                float a0r = At(xr, i0 + q), a0i = At(xi, i0 + q), a1r = At(xr, i1 + q), a1i = At(xi, i1 + q);
                At(yr, o0 + q) = a0r + a1r;
                At(yi, o0 + q) = a0i + a1i;
                float r = a0r - a1r, i = a0i - a1i;
                At(yr, o1 + q) = r * w1r - i * w1i;
                At(yi, o1 + q) = r * w1i + i * w1r;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Radix3(int m, int s, float[] w, float[] xr, float[] xi, float[] yr, float[] yi)
    {
        const float sin60 = 0.866025403784438647f;
        for (int p = 0; p < m; p++)
        {
            float w1r = w[4 * p], w1i = w[4 * p + 1], w2r = w[4 * p + 2], w2i = w[4 * p + 3];
            int i0 = s * p, i1 = i0 + s * m, i2 = i1 + s * m;
            int o0 = s * 3 * p, o1 = o0 + s, o2 = o1 + s;
            for (int q = 0; q < s; q++)
            {
                float a0r = At(xr, i0 + q), a0i = At(xi, i0 + q);
                float tr = At(xr, i1 + q) + At(xr, i2 + q), ti = At(xi, i1 + q) + At(xi, i2 + q);
                float dr = sin60 * (At(xr, i1 + q) - At(xr, i2 + q)), di = sin60 * (At(xi, i1 + q) - At(xi, i2 + q));
                float mr = a0r - 0.5f * tr, mi = a0i - 0.5f * ti;
                At(yr, o0 + q) = a0r + tr;
                At(yi, o0 + q) = a0i + ti;
                float r = mr + di, i = mi - dr;
                At(yr, o1 + q) = r * w1r - i * w1i;
                At(yi, o1 + q) = r * w1i + i * w1r;
                r = mr - di;
                i = mi + dr;
                At(yr, o2 + q) = r * w2r - i * w2i;
                At(yi, o2 + q) = r * w2i + i * w2r;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Radix4(int m, int s, float[] w, float[] xr, float[] xi, float[] yr, float[] yi)
    {
        for (int p = 0; p < m; p++)
        {
            float w1r = w[6 * p], w1i = w[6 * p + 1], w2r = w[6 * p + 2], w2i = w[6 * p + 3];
            float w3r = w[6 * p + 4], w3i = w[6 * p + 5];
            int i0 = s * p, i1 = i0 + s * m, i2 = i1 + s * m, i3 = i2 + s * m;
            int o0 = s * 4 * p, o1 = o0 + s, o2 = o1 + s, o3 = o2 + s;
            for (int q = 0; q < s; q++)
            {
                float s0r = At(xr, i0 + q) + At(xr, i2 + q), s0i = At(xi, i0 + q) + At(xi, i2 + q);
                float d0r = At(xr, i0 + q) - At(xr, i2 + q), d0i = At(xi, i0 + q) - At(xi, i2 + q);
                float s1r = At(xr, i1 + q) + At(xr, i3 + q), s1i = At(xi, i1 + q) + At(xi, i3 + q);
                float d1r = At(xr, i1 + q) - At(xr, i3 + q), d1i = At(xi, i1 + q) - At(xi, i3 + q);
                At(yr, o0 + q) = s0r + s1r;
                At(yi, o0 + q) = s0i + s1i;
                float r = d0r + d1i, i = d0i - d1r;
                At(yr, o1 + q) = r * w1r - i * w1i;
                At(yi, o1 + q) = r * w1i + i * w1r;
                r = s0r - s1r;
                i = s0i - s1i;
                At(yr, o2 + q) = r * w2r - i * w2i;
                At(yi, o2 + q) = r * w2i + i * w2r;
                r = d0r - d1i;
                i = d0i + d1r;
                At(yr, o3 + q) = r * w3r - i * w3i;
                At(yi, o3 + q) = r * w3i + i * w3r;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Radix5(int m, int s, float[] w, float[] xr, float[] xi, float[] yr, float[] yi)
    {
        const float c1 = 0.309016994374947424f, c2 = -0.809016994374947424f;
        const float s1 = 0.951056516295153572f, s2 = 0.587785252292473129f;
        for (int p = 0; p < m; p++)
        {
            float w1r = w[8 * p], w1i = w[8 * p + 1], w2r = w[8 * p + 2], w2i = w[8 * p + 3];
            float w3r = w[8 * p + 4], w3i = w[8 * p + 5], w4r = w[8 * p + 6], w4i = w[8 * p + 7];
            int i0 = s * p, i1 = i0 + s * m, i2 = i1 + s * m, i3 = i2 + s * m, i4 = i3 + s * m;
            int o0 = s * 5 * p, o1 = o0 + s, o2 = o1 + s, o3 = o2 + s, o4 = o3 + s;
            for (int q = 0; q < s; q++)
            {
                float a0r = At(xr, i0 + q), a0i = At(xi, i0 + q);
                float t1r = At(xr, i1 + q) + At(xr, i4 + q), t1i = At(xi, i1 + q) + At(xi, i4 + q);
                float t2r = At(xr, i2 + q) + At(xr, i3 + q), t2i = At(xi, i2 + q) + At(xi, i3 + q);
                float t3r = At(xr, i1 + q) - At(xr, i4 + q), t3i = At(xi, i1 + q) - At(xi, i4 + q);
                float t4r = At(xr, i2 + q) - At(xr, i3 + q), t4i = At(xi, i2 + q) - At(xi, i3 + q);
                At(yr, o0 + q) = a0r + t1r + t2r;
                At(yi, o0 + q) = a0i + t1i + t2i;
                float m1r = a0r + c1 * t1r + c2 * t2r, m1i = a0i + c1 * t1i + c2 * t2i;
                float m2r = a0r + c2 * t1r + c1 * t2r, m2i = a0i + c2 * t1i + c1 * t2i;
                float n1r = s1 * t3r + s2 * t4r, n1i = s1 * t3i + s2 * t4i;
                float n2r = s2 * t3r - s1 * t4r, n2i = s2 * t3i - s1 * t4i;
                float r = m1r + n1i, i = m1i - n1r;
                At(yr, o1 + q) = r * w1r - i * w1i;
                At(yi, o1 + q) = r * w1i + i * w1r;
                r = m2r + n2i;
                i = m2i - n2r;
                At(yr, o2 + q) = r * w2r - i * w2i;
                At(yi, o2 + q) = r * w2i + i * w2r;
                r = m2r - n2i;
                i = m2i + n2r;
                At(yr, o3 + q) = r * w3r - i * w3i;
                At(yi, o3 + q) = r * w3i + i * w3r;
                r = m1r - n1i;
                i = m1i + n1r;
                At(yr, o4 + q) = r * w4r - i * w4i;
                At(yi, o4 + q) = r * w4i + i * w4r;
            }
        }
    }
}
