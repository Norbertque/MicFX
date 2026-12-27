namespace MicFX.Audio;

/// <summary>
/// One meter update: levels in dB plus warnings. OutputLimited is the peak
/// limiter at work, OutputTooLoud the loudness guard.
/// </summary>
public readonly record struct LevelReport(float InputDb, float OutputDb, bool InputHot, bool OutputLimited, bool OutputTooLoud);

/// <summary>
/// Hands level reports from the audio thread to the UI. Reports that arrive
/// between two looks are merged (the highest levels, and any warning), so a
/// peak is never missed however rarely the UI draws. Neither side waits for
/// the other: everything fits in one number that is swapped as a whole.
/// </summary>
public sealed class LevelMailbox
{
    // 0 is empty. Otherwise bit 63 is set, bits 32-47 and 0-15 hold the levels
    // in steps of 0.01 dB above -300 dB, bits 48 to 50 the warnings.
    private const ulong Full = 1UL << 63, Hot = 1UL << 48, Limited = 1UL << 49, TooLoud = 1UL << 50;
    private const float FloorDb = -300f, StepsPerDb = 100f;
    private ulong packed;

    /// <summary>Audio thread.</summary>
    public void Post(LevelReport report)
    {
        ulong seen = Volatile.Read(ref packed);
        while (true)
        {
            ulong before = Interlocked.CompareExchange(ref packed, Merge(seen, report), seen);
            if (before == seen) return;
            seen = before; // the UI emptied it in between; at most once per look
        }
    }

    /// <summary>UI thread: everything since the last call as one report, or null when nothing came.</summary>
    public LevelReport? Take()
    {
        ulong value = Interlocked.Exchange(ref packed, 0);
        if (value == 0) return null;
        return new LevelReport(ToDb(value >> 32), ToDb(value), (value & Hot) != 0, (value & Limited) != 0, (value & TooLoud) != 0);
    }

    private static ulong Merge(ulong old, LevelReport report)
    {
        ulong input = Math.Max((old >> 32) & 0xFFFF, FromDb(report.InputDb));
        ulong output = Math.Max(old & 0xFFFF, FromDb(report.OutputDb));
        ulong warnings = (old & (Hot | Limited | TooLoud)) | (report.InputHot ? Hot : 0) |
                         (report.OutputLimited ? Limited : 0) | (report.OutputTooLoud ? TooLoud : 0);
        return Full | warnings | (input << 32) | output;
    }

    private static ulong FromDb(float db) => (ulong)Math.Clamp((db - FloorDb) * StepsPerDb, 0f, 65535f);

    private static float ToDb(ulong steps) => (steps & 0xFFFF) / StepsPerDb + FloorDb;
}
