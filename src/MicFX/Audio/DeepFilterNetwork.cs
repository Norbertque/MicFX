using System.Runtime.CompilerServices;
using static MicFX.Audio.DeepFilterNetKernels;
using W = MicFX.Audio.DeepFilterNetWeights;

namespace MicFX.Audio;

/// <summary>
/// The neural network of DeepFilterNet3, one 10 ms frame at a time: the three
/// published ONNX graphs (enc, erb_dec, df_dec) written out, with the state of
/// the causal convolutions and the GRUs kept between frames.
///
/// In: 32 normalised band levels and the lowest 96 bins of the normalised
/// spectrum. Out: a gain per band, five complex filter taps per bin for those
/// 96 bins, and an estimate of the local signal-to-noise ratio. The outputs
/// are for the frame two before the newest input (the model's lookahead).
///
/// 3.3 million multiplications per frame, 60% of them in the five GRUs.
/// Real-time safe: no allocations, locks or exceptions after construction.
/// </summary>
internal sealed class DeepFilterNetwork
{
    public const int Bands = 32;
    public const int DfBins = 96;
    public const int DfOrder = 5;
    private const int C = W.Channels;
    private const int Units = 256;

    private readonly W w;
    private readonly bool avx2;

    // State: the last two frames of the inputs, the GRUs, and the partial sums of the filter's skip path.
    private readonly float[] bandHistory = new float[3 * (Bands + 2)];
    private readonly float[] specHistory = new float[3 * 2 * (DfBins + 2)];
    private readonly AlignedBuffer[] gruStates = NewStates();
    private readonly AlignedBuffer pathSums = new(DfBins * 80);

    // One frame of activations. Each has a row of zeros on either side, the padding of the convolutions.
    private readonly AlignedBuffer e0 = Rows(32), e1 = Rows(16), e2 = Rows(8), e3 = Rows(8);
    private readonly AlignedBuffer c0 = Rows(DfBins), c1 = Rows(DfBins / 2);
    private readonly AlignedBuffer d3 = Rows(8), d2 = Rows(8), d1 = Rows(16), d0 = Rows(32);
    private readonly AlignedBuffer row = new(C);
    private readonly AlignedBuffer embedding = new(512);
    private readonly AlignedBuffer hidden = new(Units), skip = new(Units);
    private readonly AlignedBuffer gruInput = new(2 * Units), update = new(Units), reset = new(Units), candidate = new(Units);

    /// <summary>Gain per band, 0..1.</summary>
    public readonly float[] Mask = new float[Bands];

    /// <summary>Filter taps, [bin][tap, oldest frame first][re, im].</summary>
    public readonly float[] Coefficients = new float[DfBins * DfOrder * 2];

    /// <param name="portable">Use the Vector&lt;T&gt; kernels even where AVX2 is available (for the tests).</param>
    public DeepFilterNetwork(W weights, bool portable = false)
    {
        w = weights;
        avx2 = HasAvx2 && !portable;
    }

    private static AlignedBuffer Rows(int rows) => new((rows + 2) * C);

    private static AlignedBuffer[] NewStates()
    {
        var states = new AlignedBuffer[5];
        for (int i = 0; i < states.Length; i++) states[i] = new AlignedBuffer(Units);
        return states;
    }

    public void Reset()
    {
        Array.Clear(bandHistory);
        Array.Clear(specHistory);
        foreach (var state in gruStates) state.Span.Clear();
        pathSums.Span.Clear();
        Array.Clear(Mask);
        Array.Clear(Coefficients);
    }

    /// <summary>
    /// Runs one frame and returns the local SNR in dB, -15..35.
    /// <paramref name="bands"/> has 32 values, <paramref name="re"/> and <paramref name="im"/> 96 each.
    /// </summary>
    public float Process(ReadOnlySpan<float> bands, ReadOnlySpan<float> re, ReadOnlySpan<float> im)
    {
        Push(bandHistory, Bands + 2, bands);
        Push(specHistory, 2 * (DfBins + 2), re);
        im.CopyTo(specHistory.AsSpan(5 * (DfBins + 2) + 1, DfBins));

        float snr = Encode();
        DecodeMask();
        DecodeFilter();
        return snr;
    }

    /// <summary>Moves a three-frame history on by one frame and writes the new one, leaving the padding zero.</summary>
    private static void Push(float[] history, int stride, ReadOnlySpan<float> frame)
    {
        history.AsSpan(stride).CopyTo(history);
        frame.CopyTo(history.AsSpan(2 * stride + 1));
    }

    private float Encode()
    {
        // Band levels: 32 bands, then 16, 8 and 8.
        for (int f = 0; f < Bands; f++)
        {
            ref float y = ref e0.At((f + 1) * C);
            w.ErbConv0.Bias.Span.CopyTo(e0.Span.Slice((f + 1) * C, C));
            for (int t = 0; t < 3; t++)
                AddMatVec(avx2, ref w.ErbConv0.Weight.At(t * 3 * C), ref bandHistory[t * (Bands + 2) + f], 3, ref y, C);
            Relu(ref y, C);
        }
        Convolve(e0, e1, 16, 2, w.ErbConv1);
        Convolve(e1, e2, 8, 2, w.ErbConv2);
        Convolve(e2, e3, 8, 1, w.ErbConv3);

        // Spectrum: 96 bins, then 48.
        for (int f = 0; f < DfBins; f++)
        {
            Convolve3x3(ref w.DfConv0.At(0), ref specHistory[f], 2 * (DfBins + 2), ref row.At(0));
            Convolve3x3(ref w.DfConv0.At(C / 2), ref specHistory[f + DfBins + 2], 2 * (DfBins + 2), ref row.At(C / 2));
            Mix(w.DfConv0Mix.Weight, w.DfConv0Mix.Bias, c0, f);
        }
        Convolve(c0, c1, DfBins / 2, 2, w.DfConv1);

        // Together: 512 values.
        embedding.Span.Clear();
        Grouped(w.DfToEmbedding, ref c1.At(C), 32, 96, embedding, 16);
        Relu(ref embedding.At(0), 512);
        Add(ref embedding.At(0), ref e3.At(C), 512);

        hidden.Span.Clear();
        Grouped(w.EncoderIn, ref embedding.At(0), 16, 32, hidden, 16);
        Relu(ref hidden.At(0), Units);
        RunGru(w.EncoderGru, hidden, gruStates[0]);
        embedding.Span.Clear();
        Grouped(w.EncoderOut, ref gruStates[0].At(0), 16, 16, embedding, 32);
        Relu(ref embedding.At(0), 512);

        float snr = Dot(ref w.Snr.At(0), ref embedding.At(0), 512) + w.SnrBias;
        return 50f / (1f + MathF.Exp(-snr)) - 15f;
    }

    private void DecodeMask()
    {
        hidden.Span.Clear();
        Grouped(w.ErbIn, ref embedding.At(0), 16, 32, hidden, 16);
        Relu(ref hidden.At(0), Units);
        RunGru(w.ErbGru0, hidden, gruStates[1]);
        RunGru(w.ErbGru1, gruStates[1], gruStates[2]);
        d3.Span.Clear();
        Grouped(w.ErbOut, ref gruStates[2].At(0), 16, 16, d3, 32, C);
        Relu(ref d3.At(C), 512);

        // Back up through 8, 16 and 32 bands, adding the encoder's activations on the way.
        AddSkip(e3, w.Skip3, d3, 8);
        Convolve(d3, d2, 8, 1, w.Up3);
        AddSkip(e2, w.Skip2, d2, 8);
        Upsample(d2, d1, 8, w.Up2);
        AddSkip(e1, w.Skip1, d1, 16);
        Upsample(d1, d0, 16, w.Up1);
        AddSkip(e0, w.Skip0, d0, Bands);
        for (int f = 0; f < Bands; f++)
        {
            float x = Dot(ref w.MaskOut.At(0), ref d0.At(f * C), 3 * C) + w.MaskBias;
            Mask[f] = 1f / (1f + MathF.Exp(-x));
        }
    }

    private void DecodeFilter()
    {
        hidden.Span.Clear();
        Grouped(w.DfIn, ref embedding.At(0), 8, 64, hidden, 32);
        Relu(ref hidden.At(0), Units);
        RunGru(w.DfGru0, hidden, gruStates[3]);
        RunGru(w.DfGru1, gruStates[3], gruStates[4]);
        skip.Span.Clear();
        Grouped(w.DfSkip, ref embedding.At(0), 16, 32, skip, 16);
        Add(ref skip.At(0), ref gruStates[4].At(0), Units);

        var line = row.Span;
        for (int g = 0; g < 16; g++)
        {
            line.Clear();
            AddMatVec(avx2, ref w.DfOut.At(g * 16 * C), ref skip.At(g * 16), 16, ref row.At(0), C);
            Tanh(ref row.At(0), C);
            line[..60].CopyTo(Coefficients.AsSpan(g * 60));
        }

        var mixed = line.Slice(16, 16);
        for (int f = 0; f < DfBins; f++)
        {
            ref float sums = ref pathSums.At(f * 80);
            AddFrameToSums(avx2, ref w.DfPath.At(0), ref c0.At((f + 1) * C), ref sums);
            pathSums.Span.Slice(f * 80, 5).CopyTo(line);
            pathSums.Span.Slice(f * 80 + 40, 5).CopyTo(line[5..]);
            w.DfPathMix.Bias.Span.CopyTo(mixed);
            AddMatVec(avx2, ref w.DfPathMix.Weight.At(0), ref row.At(0), 10, ref row.At(16), 16);
            var taps = Coefficients.AsSpan(f * 10, 10);
            for (int i = 0; i < taps.Length; i++) taps[i] += MathF.Max(0f, mixed[i]);
        }
    }

    /// <summary>A separable convolution over three neighbouring bands with ReLU; stride 1 or 2.</summary>
    private void Convolve(AlignedBuffer x, AlignedBuffer y, int rows, int stride, W.Separable conv)
    {
        for (int f = 0; f < rows; f++)
        {
            int at = f * stride * C;
            Blend3(ref conv.Depthwise.At(0), ref x.At(at), ref x.At(at + C), ref x.At(at + 2 * C), ref row.At(0));
            Mix(conv.Pointwise, conv.Bias, y, f);
        }
    }

    /// <summary>The transposed convolution with stride 2: twice as many rows as <paramref name="rows"/>.</summary>
    private void Upsample(AlignedBuffer x, AlignedBuffer y, int rows, W.Separable conv)
    {
        ref float zero = ref x.At(0);
        for (int f = 0; f < rows; f++)
        {
            ref float here = ref x.At((f + 1) * C);
            Blend3(ref conv.Depthwise.At(0), ref zero, ref here, ref zero, ref row.At(0));
            Mix(conv.Pointwise, conv.Bias, y, 2 * f);
            Blend3(ref conv.Depthwise.At(0), ref x.At((f + 2) * C), ref zero, ref here, ref row.At(0));
            Mix(conv.Pointwise, conv.Bias, y, 2 * f + 1);
        }
    }

    /// <summary>The pointwise half of a separable convolution: <see cref="row"/> to row f of y, with ReLU.</summary>
    private void Mix(AlignedBuffer weight, AlignedBuffer bias, AlignedBuffer y, int f)
    {
        bias.Span.CopyTo(y.Span.Slice((f + 1) * C, C));
        ref float to = ref y.At((f + 1) * C);
        AddMatVec(avx2, ref weight.At(0), ref row.At(0), C, ref to, C);
        Relu(ref to, C);
    }

    private static void AddSkip(AlignedBuffer x, W.Matrix path, AlignedBuffer y, int rows)
    {
        for (int f = 1; f <= rows; f++)
            AddScaledRelu(ref x.At(f * C), ref path.Weight.At(0), ref path.Bias.At(0), ref y.At(f * C));
    }

    /// <summary>y += the grouped linear layer of x: each group of inputs only feeds its own group of outputs.</summary>
    private void Grouped(AlignedBuffer weight, ref float x, int groups, int inputs, AlignedBuffer y, int outputs, int offset = 0)
    {
        for (int g = 0; g < groups; g++)
            AddMatVec(avx2, ref weight.At(g * inputs * outputs), ref Unsafe.Add(ref x, g * inputs), inputs,
                ref y.At(offset + g * outputs), outputs);
    }

    /// <summary>One step of a GRU (ONNX's linear_before_reset form); the new state is the output.</summary>
    private void RunGru(W.Gru gru, AlignedBuffer x, AlignedBuffer state)
    {
        x.Span.CopyTo(gruInput.Span);
        state.Span.CopyTo(gruInput.Span[Units..]);

        gru.UpdateBias.Span.CopyTo(update.Span);
        AddPanels(gru.Update, ref gruInput.At(0), 2 * Units, update);
        gru.ResetBias.Span.CopyTo(reset.Span);
        AddPanels(gru.Reset, ref gruInput.At(0), 2 * Units, reset);
        Sigmoid(ref reset.At(0), Units);

        gru.RecurrentBias.Span.CopyTo(candidate.Span);
        AddPanels(gru.Recurrent, ref gruInput.At(Units), Units, candidate);
        GateRecurrent(ref candidate.At(0), ref reset.At(0), ref gru.InputBias.At(0), Units);
        AddPanels(gru.Input, ref gruInput.At(0), Units, candidate);
        UpdateState(ref state.At(0), ref update.At(0), ref candidate.At(0), Units);
    }

    private void AddPanels(AlignedBuffer weight, ref float x, int cols, AlignedBuffer y)
    {
        for (int panel = 0; panel < Units / C; panel++)
            AddMatVec(avx2, ref weight.At(panel * cols * C), ref x, cols, ref y.At(panel * C), C);
    }
}
