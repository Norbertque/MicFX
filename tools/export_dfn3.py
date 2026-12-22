"""Pack the published DeepFilterNet3 model into MicFX's weight file, with test vectors.

Source: the ONNX export in the DeepFilterNet repository (Rikorose/DeepFilterNet,
MIT or Apache-2.0), models/DeepFilterNet3_onnx.tar.gz, checked against its SHA-256.

    python export_dfn3.py [DeepFilterNet3_onnx.tar.gz]

Without an argument the archive is downloaded. Writes, relative to the repository:

    src/MicFX/Assets/dfn3.bin                     the weights
    tests/MicFX.Tests/Fixtures/dfn3-input.s16     1.7 s of synthetic voice, noise and a loud burst
    tests/MicFX.Tests/Fixtures/dfn3-model.s16     what the published graphs make of it
    tests/MicFX.Tests/Fixtures/dfn3-loud.s16      the same with the loud-voice safeguard

dfn3.bin, little endian: "DFN3", uint32 version (1), uint32 tensor count; then
per tensor a length-prefixed ASCII name, a uint8 rank, rank x uint32 dimensions
and the values as float16. The loader expects exactly the names, order and
shapes of TENSORS. Half precision changes the output by 60 to 78 dB less than
its own level on recorded speech.

The vectors come from the original float32 graphs run by ONNX Runtime; 16-bit
mono at 48 kHz, aligned with the input (MicFX itself is 1440 samples later).

Needs numpy, onnx and onnxruntime.
"""

import hashlib
import io
import os
import struct
import sys
import tarfile
import urllib.request

import numpy as np
import onnx
import onnxruntime as ort
from onnx import numpy_helper

URL = "https://raw.githubusercontent.com/Rikorose/DeepFilterNet/main/models/DeepFilterNet3_onnx.tar.gz"
SHA256 = "c94d91f70911001c946e0fabb4aa9adc37045f45a03b56008cb0c8244cb63616"
GRAPHS = ("enc", "erb_dec", "df_dec")
VERSION = 1

GRU = [("w", [1, 768, 256]), ("r", [1, 768, 256]), ("b", [1, 1536])]
# Graph, tensor name in the graph, name in dfn3.bin, shape. The graph's names are
# numbered by its exporter; the archive's checksum keeps them fixed.
TENSORS = [
    ("enc", "onnx::Conv_282", "enc.erb_conv0.weight", [64, 1, 3, 3]),
    ("enc", "onnx::Conv_283", "enc.erb_conv0.bias", [64]),
    ("enc", "erb_conv1.0.weight", "enc.erb_conv1.depthwise", [64, 1, 1, 3]),
    ("enc", "onnx::Conv_285", "enc.erb_conv1.pointwise", [64, 64, 1, 1]),
    ("enc", "onnx::Conv_286", "enc.erb_conv1.bias", [64]),
    ("enc", "erb_conv2.0.weight", "enc.erb_conv2.depthwise", [64, 1, 1, 3]),
    ("enc", "onnx::Conv_288", "enc.erb_conv2.pointwise", [64, 64, 1, 1]),
    ("enc", "onnx::Conv_289", "enc.erb_conv2.bias", [64]),
    ("enc", "erb_conv3.0.weight", "enc.erb_conv3.depthwise", [64, 1, 1, 3]),
    ("enc", "onnx::Conv_291", "enc.erb_conv3.pointwise", [64, 64, 1, 1]),
    ("enc", "onnx::Conv_292", "enc.erb_conv3.bias", [64]),
    ("enc", "df_conv0.1.weight", "enc.df_conv0.weight", [64, 1, 3, 3]),
    ("enc", "onnx::Conv_294", "enc.df_conv0.pointwise", [64, 64, 1, 1]),
    ("enc", "onnx::Conv_295", "enc.df_conv0.bias", [64]),
    ("enc", "df_conv1.0.weight", "enc.df_conv1.depthwise", [64, 1, 1, 3]),
    ("enc", "onnx::Conv_297", "enc.df_conv1.pointwise", [64, 64, 1, 1]),
    ("enc", "onnx::Conv_298", "enc.df_conv1.bias", [64]),
    ("enc", "df_fc_emb.0.weight", "enc.df_fc_emb.weight", [32, 96, 16]),
    ("enc", "emb_gru.linear_in.0.weight", "enc.linear_in.weight", [16, 32, 16]),
    *(("enc", f"/emb_gru/Constant_{3 + i}_output_0", f"enc.gru.{n}", s) for i, (n, s) in enumerate(GRU)),
    ("enc", "emb_gru.linear_out.0.weight", "enc.linear_out.weight", [16, 16, 32]),
    ("enc", "onnx::MatMul_337", "enc.lsnr.weight", [512, 1]),
    ("enc", "lsnr_fc.0.bias", "enc.lsnr.bias", [1]),
    ("erb_dec", "emb_gru.linear_in.0.weight", "erb.linear_in.weight", [16, 32, 16]),
    *(("erb_dec", f"/emb_gru/Constant_{3 + i}_output_0", f"erb.gru0.{n}", s) for i, (n, s) in enumerate(GRU)),
    *(("erb_dec", f"/emb_gru/Constant_{9 + i}_output_0", f"erb.gru1.{n}", s) for i, (n, s) in enumerate(GRU)),
    ("erb_dec", "emb_gru.linear_out.0.weight", "erb.linear_out.weight", [16, 16, 32]),
    ("erb_dec", "onnx::Conv_288", "erb.conv3p.weight", [64, 1, 1, 1]),
    ("erb_dec", "onnx::Conv_289", "erb.conv3p.bias", [64]),
    ("erb_dec", "convt3.0.weight", "erb.convt3.depthwise", [64, 1, 1, 3]),
    ("erb_dec", "onnx::Conv_291", "erb.convt3.pointwise", [64, 64, 1, 1]),
    ("erb_dec", "onnx::Conv_292", "erb.convt3.bias", [64]),
    ("erb_dec", "onnx::Conv_294", "erb.conv2p.weight", [64, 1, 1, 1]),
    ("erb_dec", "onnx::Conv_295", "erb.conv2p.bias", [64]),
    ("erb_dec", "convt2.0.weight", "erb.convt2.depthwise", [64, 1, 1, 3]),
    ("erb_dec", "onnx::Conv_297", "erb.convt2.pointwise", [64, 64, 1, 1]),
    ("erb_dec", "onnx::Conv_298", "erb.convt2.bias", [64]),
    ("erb_dec", "onnx::Conv_300", "erb.conv1p.weight", [64, 1, 1, 1]),
    ("erb_dec", "onnx::Conv_301", "erb.conv1p.bias", [64]),
    ("erb_dec", "convt1.0.weight", "erb.convt1.depthwise", [64, 1, 1, 3]),
    ("erb_dec", "onnx::Conv_303", "erb.convt1.pointwise", [64, 64, 1, 1]),
    ("erb_dec", "onnx::Conv_304", "erb.convt1.bias", [64]),
    ("erb_dec", "onnx::Conv_306", "erb.conv0p.weight", [64, 1, 1, 1]),
    ("erb_dec", "onnx::Conv_307", "erb.conv0p.bias", [64]),
    ("erb_dec", "onnx::Conv_309", "erb.conv0_out.weight", [1, 64, 1, 3]),
    ("erb_dec", "onnx::Conv_310", "erb.conv0_out.bias", [1]),
    ("df_dec", "df_gru.linear_in.0.weight", "df.linear_in.weight", [8, 64, 32]),
    *(("df_dec", f"onnx::GRU_{291 + i}", f"df.gru0.{n}", s) for i, (n, s) in enumerate(GRU)),
    *(("df_dec", f"onnx::GRU_{311 + i}", f"df.gru1.{n}", s) for i, (n, s) in enumerate(GRU)),
    ("df_dec", "df_skip.weight", "df.skip.weight", [16, 32, 16]),
    ("df_dec", "df_convp.1.weight", "df.convp.weight", [10, 32, 5, 1]),
    ("df_dec", "onnx::Conv_268", "df.convp.pointwise", [10, 10, 1, 1]),
    ("df_dec", "onnx::Conv_269", "df.convp.bias", [10]),
    ("df_dec", "df_out.0.weight", "df.out.weight", [16, 16, 60]),
]


def read_archive(path):
    if path is None:
        with urllib.request.urlopen(URL) as response:
            data = response.read()
    else:
        with open(path, "rb") as f:
            data = f.read()
    digest = hashlib.sha256(data).hexdigest()
    if digest != SHA256:
        raise SystemExit(f"unexpected archive: sha256 {digest}")
    graphs = {}
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tar:
        for member in tar.getmembers():
            name, ext = os.path.splitext(os.path.basename(member.name))
            if ext == ".onnx" and name in GRAPHS:
                graphs[name] = tar.extractfile(member).read()
    missing = [g for g in GRAPHS if g not in graphs]
    if missing:
        raise SystemExit(f"the archive has no {', '.join(missing)}.onnx")
    return graphs


def tensors(graph):
    model = onnx.load_from_string(graph).graph
    found = {t.name: numpy_helper.to_array(t) for t in model.initializer}
    for node in model.node:
        if node.op_type == "Constant":
            for a in node.attribute:
                if a.name == "value":
                    found[node.output[0]] = numpy_helper.to_array(a.t)
    return found


def write_weights(graphs, path):
    found = {g: tensors(graphs[g]) for g in GRAPHS}
    out = io.BytesIO()
    out.write(b"DFN3" + struct.pack("<II", VERSION, len(TENSORS)))
    values = 0
    for graph, source, name, shape in TENSORS:
        x = found[graph][source]
        if list(x.shape) != shape or x.dtype != np.float32:
            raise SystemExit(f"{graph} {source}: {x.dtype} {list(x.shape)}, expected float32 {shape}")
        half = x.astype("<f2")
        half[np.abs(half) < 2.0 ** -14] = 0  # no subnormals; at most 6e-5 off
        if not np.isfinite(half).all():
            raise SystemExit(f"{name} does not fit half precision")
        encoded = name.encode("ascii")
        out.write(struct.pack("<B", len(encoded)) + encoded)
        out.write(struct.pack(f"<B{len(shape)}I", len(shape), *shape))
        out.write(half.tobytes())
        values += x.size
    with open(path, "wb") as f:
        f.write(out.getvalue())
    return values, out.getvalue()


# ---- reference: the published graphs with DeepFilterNet's own signal processing ----

FFT, HOP, DF_BINS, DF_ORDER = 960, 480, 96, 5
WINDOW = np.sin(np.pi / 2 * np.sin(np.pi * (np.arange(FFT) + 0.5) / FFT) ** 2)
ERB = np.array([2] * 13 + [5, 5, 7, 7, 8, 10, 12, 13, 15, 18, 20, 24, 28, 31, 37, 42, 50, 56, 67])


def features(spec):
    """Log band energies and the lowest 96 bins, each normalised with a 1 s running mean."""
    edges = np.cumsum(np.concatenate([[0], ERB[:-1]]))
    energy = 10 * np.log10(np.add.reduceat(np.abs(spec) ** 2, edges, axis=1) / ERB + 1e-10)
    mean, unit = np.linspace(-60, -90, 32), np.linspace(0.001, 0.0001, DF_BINS)
    feat_erb = np.zeros((1, 1, len(spec), 32), np.float32)
    feat_spec = np.zeros((1, 2, len(spec), DF_BINS), np.float32)
    for t, frame in enumerate(spec[:, :DF_BINS]):
        mean = energy[t] * 0.01 + mean * 0.99
        unit = np.abs(frame) * 0.01 + unit * 0.99
        feat_erb[0, 0, t] = (energy[t] - mean) / 40
        feat_spec[0, 0, t], feat_spec[0, 1, t] = (frame / np.sqrt(unit)).real, (frame / np.sqrt(unit)).imag
    return feat_erb, feat_spec


def enhance(graphs, x):
    """The model's output spectra, the matching input spectra and the local SNR, all per output frame."""
    padded = np.concatenate([np.zeros(HOP), x, np.zeros(2 * HOP + FFT)])
    frames = (len(padded) - FFT) // HOP + 1
    spec = np.stack([np.fft.rfft(padded[t * HOP:t * HOP + FFT] * WINDOW) for t in range(frames)]) / FFT
    feat_erb, feat_spec = features(spec)
    run = {g: ort.InferenceSession(graphs[g], providers=["CPUExecutionProvider"]) for g in GRAPHS}
    names = [o.name for o in run["enc"].get_outputs()]
    enc = dict(zip(names, run["enc"].run(None, {"feat_erb": feat_erb, "feat_spec": feat_spec})))
    mask = run["erb_dec"].run(None, {k: enc[k] for k in ("emb", "e3", "e2", "e1", "e0")})[0].reshape(frames, 32)
    coefs = run["df_dec"].run(["coefs"], {k: enc[k] for k in ("emb", "c0")})[0].reshape(frames, DF_BINS, DF_ORDER, 2)
    coefs = coefs[..., 0] + 1j * coefs[..., 1]

    # The network's answer at step t is for frame t - 2; the filter runs over frames t - 4 .. t.
    history = np.concatenate([np.zeros((DF_ORDER - 1, spec.shape[1])), spec])
    out = np.zeros((frames - 2, spec.shape[1]), complex)
    for t in range(2, frames):
        out[t - 2] = spec[t - 2] * np.repeat(mask[t], ERB)
        out[t - 2, :DF_BINS] = np.sum(coefs[t] * history[t:t + DF_ORDER, :DF_BINS].T, axis=1)
    return out, spec[:frames - 2], enc["lsnr"].reshape(-1)[2:]


def keep_loud_voice(noisy, clean, lsnr, margin=5, floor=0.5, hold=12, span=6):
    """A sound about as loud as the talker's normal voice for `hold` frames is cut by 6 dB at most."""
    level = [10 * np.log10((np.abs(s[:, 2:200]) ** 2).sum(axis=1) + 1e-12) for s in (noisy, clean)]
    out, talker, keep = clean.copy(), None, 0.0
    for t, (before, after) in enumerate(zip(*level)):
        if lsnr[t] > 10 and after > before - 3:
            talker = before if talker is None else talker
            talker += (before - talker) * (0.02 if before > talker else 0.004)
        steady = level[0][max(0, t - hold + 1):t + 1].min()
        want = 0 if talker is None else np.clip((steady - (talker - margin)) / span, 0, 1)
        want *= np.clip((before - after - 6) / 6, 0, 1)
        keep += (want - keep) * (0.5 if want > keep else 0.2)
        out[t] = clean[t] * (1 - floor * keep) + noisy[t] * floor * keep
    return out


def synthesis(spec, length):
    y = np.zeros(len(spec) * HOP + FFT)
    for t, frame in enumerate(np.fft.irfft(spec, FFT, axis=1)):
        y[t * HOP:t * HOP + FFT] += frame * FFT * WINDOW
    return y[HOP:HOP + length]


def pcm16(x):
    return np.clip(np.rint(x * 32768), -32768, 32767).astype("<i2")


def test_signal():
    """Two sung vowels over fan-like noise (the model takes only the second one for speech), then a
    loud hiss, which the model removes and the safeguard keeps."""
    rng, rate = np.random.default_rng(3), 48000
    n = rate * 17 // 10
    t = np.arange(n) / rate
    f0 = 130 * 2 ** (0.25 * np.sin(2 * np.pi * 0.9 * t))
    phase = 2 * np.pi * np.cumsum(f0) / rate
    voice = np.zeros(n)
    for formants, start, stop in (((730, 1090, 2440), 0.12, 0.6), ((300, 2200, 3000), 0.68, 1.15)):
        envelope = np.clip((t - start) / 0.04, 0, 1) * np.clip((stop - t) / 0.08, 0, 1)
        for k in range(1, 60):
            f = k * f0
            gain = sum(a / (1 + ((f - c) / (60 + 0.06 * c)) ** 2) for a, c in zip((1, 0.6, 0.3), formants))
            voice += envelope * (gain + 0.004) * np.sin(k * phase)
    noise = np.fft.irfft(np.fft.rfft(rng.standard_normal(n)) / (1 + np.fft.rfftfreq(n, 1 / rate) / 500), n)
    hiss = rng.standard_normal(n) * ((t > 1.25) & (t < 1.55))
    x = 0.08 * voice / voice.std() + 0.006 * noise / noise.std() + 0.12 * hiss
    return pcm16(x)


def main(argv):
    graphs = read_archive(argv[0] if argv else None)
    root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
    path = os.path.normpath(os.path.join(root, "src", "MicFX", "Assets", "dfn3.bin"))
    values, data = write_weights(graphs, path)
    print(f"file      {path}")
    print(f"size      {len(data)} ({len(TENSORS)} tensors, {values} values)")
    print(f"sha256    {hashlib.sha256(data).hexdigest()}")

    pcm = test_signal()
    x = pcm / 32768.0
    clean, noisy, lsnr = enhance(graphs, x)
    vectors = {"input": pcm}
    for name, spec in (("model", clean), ("loud", keep_loud_voice(noisy, clean, lsnr))):
        vectors[name] = pcm16(synthesis(spec, len(x)))
    for name, samples in vectors.items():
        file = os.path.normpath(os.path.join(root, "tests", "MicFX.Tests", "Fixtures", f"dfn3-{name}.s16"))
        samples.tofile(file)
        steps = [f"{20 * np.log10(np.sqrt(np.mean((c / 32768.0) ** 2)) + 1e-9):.0f}" for c in np.array_split(samples, 17)]
        print(f"vector    {os.path.basename(file):16} dBFS per 100 ms: {' '.join(steps)}")
    print(f"lsnr      {' '.join(f'{v:.0f}' for v in lsnr[::10])}")


if __name__ == "__main__":
    main(sys.argv[1:])
