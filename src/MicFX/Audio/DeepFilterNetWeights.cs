using System.IO;
using System.Runtime.InteropServices;

namespace MicFX.Audio;

/// <summary>
/// The weights of DeepFilterNet3, read from Assets/dfn3.bin (made by
/// tools/export_dfn3.py, which describes the format) and rearranged for
/// <see cref="DeepFilterNetKernels"/>: every matrix is stored in columns of 64,
/// 32 or 16 consecutive rows. Read-only after loading, so all instances share
/// one copy (8.5 MB).
/// </summary>
internal sealed class DeepFilterNetWeights
{
    private const string ResourceName = "MicFX.dfn3.bin";
    private const uint Version = 1;

    /// <summary>The channels of every convolution.</summary>
    public const int Channels = 64;

    private static readonly Lazy<DeepFilterNetWeights> shared = new(LoadEmbedded);

    /// <summary>The embedded weights, loaded on first use (about 30 ms). Throws when they are missing or damaged.</summary>
    public static DeepFilterNetWeights Shared => shared.Value;

    /// <summary>A pointwise (or grouped) matrix with its bias; for grouped ones the groups follow each other.</summary>
    public sealed record Matrix(AlignedBuffer Weight, AlignedBuffer Bias);

    /// <summary>A depthwise convolution over three neighbouring bands, then a pointwise one.</summary>
    public sealed record Separable(AlignedBuffer Depthwise, AlignedBuffer Pointwise, AlignedBuffer Bias);

    /// <summary>
    /// A GRU of 256 units with 256 inputs. The update and reset gates see input
    /// and state together (512 columns); the candidate state needs them apart.
    /// </summary>
    public sealed record Gru(AlignedBuffer Update, AlignedBuffer Reset, AlignedBuffer Input, AlignedBuffer Recurrent,
        AlignedBuffer UpdateBias, AlignedBuffer ResetBias, AlignedBuffer InputBias, AlignedBuffer RecurrentBias);

    // Encoder
    public readonly Matrix ErbConv0;          // 3 frames x 3 bands to 64 channels
    public readonly Separable ErbConv1, ErbConv2, ErbConv3;
    public readonly AlignedBuffer DfConv0;    // 3 frames x 3 bins, re and im, to 32 channels each
    public readonly Matrix DfConv0Mix;
    public readonly Separable DfConv1;
    public readonly AlignedBuffer DfToEmbedding, EncoderIn, EncoderOut;
    public readonly Gru EncoderGru;
    public readonly AlignedBuffer Snr;
    public readonly float SnrBias;

    // Mask decoder
    public readonly AlignedBuffer ErbIn, ErbOut;
    public readonly Gru ErbGru0, ErbGru1;
    public readonly Matrix Skip3, Skip2, Skip1, Skip0;
    public readonly Separable Up3, Up2, Up1;
    public readonly AlignedBuffer MaskOut;
    public readonly float MaskBias;

    // Deep filter decoder
    public readonly AlignedBuffer DfIn, DfSkip, DfOut;
    public readonly Gru DfGru0, DfGru1;
    public readonly AlignedBuffer DfPath;     // see AddFrameToSums
    public readonly Matrix DfPathMix;

    private static DeepFilterNetWeights LoadEmbedded()
    {
        using var stream = typeof(DeepFilterNetWeights).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("the DeepFilterNet3 weights are not in this build");
        return new DeepFilterNetWeights(stream);
    }

    public DeepFilterNetWeights(Stream stream)
    {
        using var data = new BinaryReader(stream);
        if (data.ReadUInt32() != 0x334E4644) throw new InvalidDataException("not a DeepFilterNet3 weight file"); // "DFN3"
        uint version = data.ReadUInt32();
        if (version != Version) throw new InvalidDataException($"weight file version {version}, expected {Version}");
        uint count = data.ReadUInt32();
        int read = 0;

        // Every tensor must have the expected name and shape, in the exporter's order.
        float[] Next(string name, params int[] shape)
        {
            string found = new(data.ReadChars(data.ReadByte()));
            var dims = new int[data.ReadByte()];
            for (int i = 0; i < dims.Length; i++) dims[i] = data.ReadInt32();
            if (found != name || !dims.AsSpan().SequenceEqual(shape))
                throw new InvalidDataException($"weight file: found {found} [{string.Join(", ", dims)}], expected {name} [{string.Join(", ", shape)}]");
            int length = 1;
            foreach (int d in shape) length *= d;
            var half = new Half[length];
            data.BaseStream.ReadExactly(MemoryMarshal.AsBytes(half.AsSpan()));
            var values = new float[length];
            for (int i = 0; i < length; i++) values[i] = (float)half[i];
            read++;
            return values;
        }

        AlignedBuffer Bias(string name, int length = Channels) => Copy(Next(name, length));

        // ONNX stores [output, input]; the kernels want one input's column after the other.
        AlignedBuffer Pointwise(string name) =>
            Pack(Next(name, Channels, Channels, 1, 1), Channels, Channels, (w, row, col) => w[row * Channels + col]);

        AlignedBuffer Depthwise(string name) =>
            Pack(Next(name, Channels, 1, 1, 3), Channels, 3, (w, row, col) => w[row * 3 + col]);

        // [group, input, output] is already in columns, as long as the outputs fill whole vectors.
        AlignedBuffer Grouped(string name, int groups, int inputs, int outputs) => Copy(Next(name, groups, inputs, outputs));

        Separable Conv(string name)
        {
            var depthwise = Depthwise(name + ".depthwise");
            var pointwise = Pointwise(name + ".pointwise");
            return new Separable(depthwise, pointwise, Bias(name + ".bias"));
        }

        Matrix SkipPath(string name)
        {
            var weight = Copy(Next(name + ".weight", Channels, 1, 1, 1));
            return new Matrix(weight, Bias(name + ".bias"));
        }

        Gru ReadGru(string name)
        {
            const int n = 256;
            float[] w = Next(name + ".w", 1, 3 * n, n), r = Next(name + ".r", 1, 3 * n, n), b = Next(name + ".b", 1, 6 * n);
            // Gate order in ONNX: update, reset, candidate; the bias has the input's three, then the state's.
            AlignedBuffer Gate(int gate) => PackPanels(2 * n, (row, col) =>
                col < n ? w[(gate * n + row) * n + col] : r[(gate * n + row) * n + col - n]);
            AlignedBuffer GateBias(int gate) => Pack(b, n, 1, (v, row, _) => v[gate * n + row] + v[(gate + 3) * n + row]);
            return new Gru(Gate(0), Gate(1),
                PackPanels(n, (row, col) => w[(2 * n + row) * n + col]),
                PackPanels(n, (row, col) => r[(2 * n + row) * n + col]),
                GateBias(0), GateBias(1),
                Copy(b.AsSpan(2 * n, n)), Copy(b.AsSpan(5 * n, n)));
        }

        var erbConv0 = Pack(Next("enc.erb_conv0.weight", Channels, 1, 3, 3), Channels, 9, (w, row, col) => w[row * 9 + col]);
        ErbConv0 = new Matrix(erbConv0, Bias("enc.erb_conv0.bias"));
        ErbConv1 = Conv("enc.erb_conv1");
        ErbConv2 = Conv("enc.erb_conv2");
        ErbConv3 = Conv("enc.erb_conv3");
        // Channels 0-31 are computed from the real part, 32-63 from the imaginary part.
        DfConv0 = Pack(Next("enc.df_conv0.weight", Channels, 1, 3, 3), Channels, 9, (w, row, col) => w[row * 9 + col]);
        var dfConv0Mix = Pointwise("enc.df_conv0.pointwise");
        DfConv0Mix = new Matrix(dfConv0Mix, Bias("enc.df_conv0.bias"));
        DfConv1 = Conv("enc.df_conv1");
        DfToEmbedding = Grouped("enc.df_fc_emb.weight", 32, 96, 16);
        EncoderIn = Grouped("enc.linear_in.weight", 16, 32, 16);
        EncoderGru = ReadGru("enc.gru");
        EncoderOut = Grouped("enc.linear_out.weight", 16, 16, 32);
        Snr = Copy(Next("enc.lsnr.weight", 512, 1));
        SnrBias = Next("enc.lsnr.bias", 1)[0];

        ErbIn = Grouped("erb.linear_in.weight", 16, 32, 16);
        ErbGru0 = ReadGru("erb.gru0");
        ErbGru1 = ReadGru("erb.gru1");
        ErbOut = Grouped("erb.linear_out.weight", 16, 16, 32);
        Skip3 = SkipPath("erb.conv3p");
        Up3 = Conv("erb.convt3");
        Skip2 = SkipPath("erb.conv2p");
        Up2 = Conv("erb.convt2");
        Skip1 = SkipPath("erb.conv1p");
        Up1 = Conv("erb.convt1");
        Skip0 = SkipPath("erb.conv0p");
        MaskOut = Pack(Next("erb.conv0_out.weight", 1, Channels, 1, 3), Channels, 3, (w, row, col) => w[row * 3 + col]);
        MaskBias = Next("erb.conv0_out.bias", 1)[0];

        DfIn = Grouped("df.linear_in.weight", 8, 64, 32);
        DfGru0 = ReadGru("df.gru0");
        DfGru1 = ReadGru("df.gru1");
        DfSkip = Grouped("df.skip.weight", 16, 32, 16);
        // [output, input of the group, lag, 1] to two groups of 32 columns with 25 of 32 rows in use:
        // the outputs of this frame first (the newest lag, 4), then those of the following frames.
        var path = Next("df.convp.weight", 10, 32, 5, 1);
        DfPath = Pack(path, 32, 64, (w, row, col) =>
            row >= 25 ? 0f : w[((col / 32 * 5 + row % 5) * 32 + col % 32) * 5 + 4 - row / 5]);
        var dfPathMix = Pack(Next("df.convp.pointwise", 10, 10, 1, 1), 16, 10, (w, row, col) => row < 10 ? w[row * 10 + col] : 0f);
        DfPathMix = new Matrix(dfPathMix, Pack(Next("df.convp.bias", 10), 16, 1, (w, row, _) => row < 10 ? w[row] : 0f));
        // 60 outputs per group, padded to 64.
        DfOut = Pack(Next("df.out.weight", 16, 16, 60), 64, 16 * 16, (w, row, col) => row < 60 ? w[col * 60 + row] : 0f);

        if (read != count) throw new InvalidDataException($"weight file with {count} tensors, expected {read}");
    }

    private static AlignedBuffer Copy(ReadOnlySpan<float> values)
    {
        var buffer = new AlignedBuffer(values.Length);
        values.CopyTo(buffer.Span);
        return buffer;
    }

    /// <summary>One column of <paramref name="rows"/> values after the other.</summary>
    private static AlignedBuffer Pack(float[] w, int rows, int cols, Func<float[], int, int, float> at)
    {
        var buffer = new AlignedBuffer(rows * cols);
        var to = buffer.Span;
        for (int col = 0; col < cols; col++)
            for (int row = 0; row < rows; row++)
                to[col * rows + row] = at(w, row, col);
        return buffer;
    }

    /// <summary>256 rows as four panels of 64, each stored like <see cref="Pack"/>.</summary>
    private static AlignedBuffer PackPanels(int cols, Func<int, int, float> at)
    {
        var buffer = new AlignedBuffer(256 * cols);
        var to = buffer.Span;
        int i = 0;
        for (int panel = 0; panel < 256; panel += 64)
            for (int col = 0; col < cols; col++)
                for (int row = 0; row < 64; row++)
                    to[i++] = at(panel + row, col);
        return buffer;
    }
}
