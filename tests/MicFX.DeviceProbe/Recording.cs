using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MicFX.DeviceProbe;

/// <summary>Everything one capture stream delivered, and when.</summary>
internal sealed class Recording
{
    private readonly IWaveIn capture;
    private readonly List<float> samples = new(48000 * 2 * 15);
    private readonly List<(long Frames, long Ticks)> arrivals = new(4096); // frames received up to and including a packet

    public string Name { get; }
    public WaveFormat Format => capture.WaveFormat;
    public Exception? Error { get; private set; }
    public int Packets => arrivals.Count;
    public long StopMs { get; private set; }

    public Recording(string name, IWaveIn capture)
    {
        Name = name;
        this.capture = capture;
        capture.RecordingStopped += (_, e) => Error = e.Exception;
        capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded == 0) return;
            samples.AddRange(MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded)));
            arrivals.Add((samples.Count / Format.Channels, Stopwatch.GetTimestamp()));
        };
    }

    public void Start() => capture.StartRecording();

    public void Stop()
    {
        var clock = Stopwatch.StartNew();
        capture.StopRecording();
        capture.Dispose();
        StopMs = clock.ElapsedMilliseconds;
    }

    /// <summary>
    /// Lines the other recording up with this one, by a piece of the noise in
    /// it, and compares what they have in common: a lost or repeated packet
    /// makes everything after it differ.
    /// </summary>
    public (int Same, int Compared, double LaterMs) CompareWith(Recording other)
    {
        int channels = Format.Channels;
        var a = CollectionsMarshal.AsSpan(samples);
        var b = CollectionsMarshal.AsSpan(other.samples);
        int first = a.IndexOfAnyExcept(0f);
        if (first < 0) return (0, 0, 0);
        first = (first / channels + 480) * channels;
        if (first + 256 > a.Length) return (0, 0, 0);
        int there = b.IndexOf(a.Slice(first, 256));
        if (there < 0) return (0, 0, 0);

        int count = Math.Min(a.Length - first, b.Length - there) / channels, same = 0;
        for (int i = 0; i < count; i++)
            if (a.Slice(first + i * channels, channels).SequenceEqual(b.Slice(there + i * channels, channels))) same++;

        long shift = (there - first) / channels; // frame n here is frame n + shift there
        var later = new List<double>();
        int k = 0;
        foreach (var (frames, ticks) in arrivals)
        {
            while (k < other.arrivals.Count && other.arrivals[k].Frames < frames + shift) k++;
            if (k == other.arrivals.Count) break;
            later.Add((other.arrivals[k].Ticks - ticks) * 1000.0 / Stopwatch.Frequency);
        }
        later.Sort();
        return (same, count, later.Count == 0 ? double.NaN : later[later.Count / 2]);
    }
}
