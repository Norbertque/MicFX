using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicFX.Models;

public class SoundClipSetting
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public float Volume { get; set; } = 1f;
    public bool Loop { get; set; }
    public uint HotkeyMods { get; set; }   // Win32 MOD_* flags; 0 + HotkeyVk 0 = default slot hotkey
    public uint HotkeyVk { get; set; }
    public string? HotkeyText { get; set; }
    /// <summary>Integrated loudness (BS.1770), measured once; null until measured.</summary>
    public double? LoudnessLufs { get; set; }
    /// <summary>Seconds of silent lead-in to skip, measured once; null until measured.</summary>
    public double? StartSeconds { get; set; }
    public bool SkipSilence { get; set; } = true;
}

/// <summary>
/// A snapshot of the sound-shaping settings (not devices, not soundboard): a
/// named profile, or what one of the two mics is set to (see <see cref="MicSettings"/>).
/// </summary>
public class Profile
{
    /// <summary>For the settings of a mic: the profile they came from, "" for none.</summary>
    public string Name { get; set; } = "";
    public float MicGain { get; set; } = 1f;
    /// <summary>Only in files from before 1.15 (see <see cref="AppSettings.FoldInMasterVolume"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? MasterVolume { get; set; }
    public bool GateEnabled { get; set; }
    public float GateThresholdDb { get; set; } = -45f;
    public bool DenoiseEnabled { get; set; }
    public float DenoiseStrengthDb { get; set; } = 18f;
    public string DenoiseMode { get; set; } = "Ai";
    public float AiMaxReductionDb { get; set; } = 60f;   // 60 = no limit
    public bool VoiceGateEnabled { get; set; }
    public bool CompressorEnabled { get; set; }
    public float CompressorAmount { get; set; } = 50f;
    public float[] EqGainsDb { get; set; } = new float[10];
    // AI voice: null (profiles saved before 1.12) leaves the current setting alone.
    public bool? AiVoiceEnabled { get; set; }
    /// <summary>Voice model (.onnx) the profile uses; null keeps whatever is loaded.</summary>
    public string? AiVoiceModelPath { get; set; }
    /// <summary>
    /// The model's .index file when it was chosen by hand, "" to find it next to the model.
    /// Null (profiles saved before this was stored) keeps the current one, unless the
    /// profile changes the model: another voice's index must not be used.
    /// </summary>
    public string? AiVoiceIndexPath { get; set; }
    public float? AiVoicePitch { get; set; }
    public float? AiVoiceIndexRate { get; set; }

    public Profile Copy(string name)
    {
        var copy = (Profile)MemberwiseClone();
        copy.Name = name;
        copy.EqGainsDb = (float[])EqGainsDb.Clone();
        return copy;
    }
}

public class AppSettings
{
    /// <summary>Violet, the first theme swatch.</summary>
    public const string DefaultAccentColor = "#7C5CFF";

    public string? InputDeviceId { get; set; }
    public string? InputDeviceName { get; set; }
    /// <summary>Optional mic that takes over automatically whenever it is connected.</summary>
    public string? PreferredInputDeviceId { get; set; }
    /// <summary>Friendly name of the above, so it can still be shown while unplugged.</summary>
    public string? PreferredInputDeviceName { get; set; }
    public string? OutputDeviceId { get; set; }
    public string? MonitorDeviceId { get; set; }
    public string? MonitorDeviceName { get; set; }
    public bool MonitorEnabled { get; set; }
    public float MonitorVoiceVolume { get; set; } = 1f;
    public float MonitorSoundVolume { get; set; } = 1f;
    public float MicGain { get; set; } = 1f;
    /// <summary>Only in files from before 1.15 (see <see cref="FoldInMasterVolume"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? MasterVolume { get; set; }
    public float SoundboardVolume { get; set; } = 0.8f;
    public bool GateEnabled { get; set; }
    public float GateThresholdDb { get; set; } = -45f;
    public bool DenoiseEnabled { get; set; }
    public float DenoiseStrengthDb { get; set; } = 18f;
    public string DenoiseMode { get; set; } = "Ai";
    public float AiMaxReductionDb { get; set; } = 60f;   // 60 = no limit
    public bool VoiceGateEnabled { get; set; }
    public bool CompressorEnabled { get; set; }
    public float CompressorAmount { get; set; } = 50f;
    public float[] EqGainsDb { get; set; } = new float[10];
    public List<SoundClipSetting> Sounds { get; set; } = new();
    public List<Profile> Profiles { get; set; } = new();
    /// <summary>The profile of the mic that <see cref="AutoSwitchMicLive"/> names.</summary>
    public string? ActiveProfile { get; set; }
    /// <summary>
    /// What each mic choice sounds like. The settings above are those of the mic that is
    /// (or was last) running, and the copy of them here is brought up to date at every save.
    /// Null until it is first needed. All of it is looked after by <see cref="MicSettings"/>.
    /// </summary>
    public Profile? MainMicSound { get; set; }
    public Profile? AutoSwitchMicSound { get; set; }
    public bool AutoSwitchMicLive { get; set; }
    public bool CableNoticeDismissed { get; set; }
    public int EqBandCount { get; set; } = 10;
    public string LatencyMode { get; set; } = "Normal";
    public bool MatchClipLoudness { get; set; } = true;
    /// <summary>Global hotkey that stops every clip; 0/0 = the default Ctrl+Alt+0.</summary>
    public uint StopAllHotkeyMods { get; set; }
    public uint StopAllHotkeyVk { get; set; }
    public string AccentColor { get; set; } = DefaultAccentColor;
    public bool AiVoiceEnabled { get; set; }
    public string? AiVoiceModelPath { get; set; }
    /// <summary>Pitch shift in semitones before the voice model.</summary>
    public float AiVoicePitch { get; set; }
    /// <summary>"Cuda" (NVIDIA GPU) or "Cpu".</summary>
    public string AiVoiceBackend { get; set; } = "Cuda";
    /// <summary>"Short", "Normal" or "Safe" (see AiVoiceDelay).</summary>
    public string AiVoiceDelay { get; set; } = "Normal";
    /// <summary>"Standard", "High" or "Best" (see AiVoiceQuality).</summary>
    public string AiVoiceQuality { get; set; } = "Standard";
    /// <summary>RVC's index rate, 0..1: how strongly the voice follows the model's .index file.</summary>
    public float AiVoiceIndexRate { get; set; } = 0.75f;
    /// <summary>An .index file chosen by hand; null finds the one next to the voice model.</summary>
    public string? AiVoiceIndexPath { get; set; }
    /// <summary>The user accepted NVIDIA's license for the CUDA and cuDNN downloads.</summary>
    public bool AiVoiceNvidiaAccepted { get; set; }

    /// <summary>Where MicFX keeps its settings and downloads (%APPDATA%\MicFX).</summary>
    public static string SettingsDir =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicFX");

    private static string DefaultPath => System.IO.Path.Combine(SettingsDir, "settings.json");

    /// <summary>What to tell the user when the settings file could not be read; null when all is well.</summary>
    [JsonIgnore]
    public string? LoadProblem { get; private set; }

    // What the file holds, as far as this instance knows: skips needless
    // writes. Null while the file is missing or could not be read, which also
    // keeps a damaged file from replacing the good backup.
    private string? savedJson;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Reads the settings. When the file is damaged, a copy is kept as
    /// settings.damaged.json and the previous save (settings.json.bak) is used
    /// instead; without one, MicFX starts with defaults. A missing file is a
    /// first run, or a deliberate reset by deleting it, so the backup is not
    /// used then.
    /// </summary>
    /// <param name="path">For tests; the default is settings.json in SettingsDir.</param>
    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return new AppSettings();
        if (Read(path) is { } settings) return settings;

        settings = Read(BackupPath(path));
        bool restored = settings != null;
        settings ??= new AppSettings();
        settings.savedJson = null; // not what the main file holds
        // Replace the damaged file now: a crash before the next save must not
        // end up here again. Save keeps a copy of it.
        bool kept = settings.Save(path);
        settings.LoadProblem = "The settings file could not be read. " +
            (restored ? "MicFX went back to the previous save." : "MicFX starts with default settings.") +
            (kept ? $" The unreadable file is kept as {System.IO.Path.GetFileName(DamagedPath(path))}." : "");
        return settings;
    }

    /// <summary>The settings in a file, or null when it is missing, unreadable or damaged.</summary>
    private static AppSettings? Read(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                string json = File.ReadAllText(path);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings != null) settings.savedJson = json;
                settings?.FoldInMasterVolume();
                return settings;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 40 && File.Exists(path))
            {
                Thread.Sleep(50); // a virus scanner or backup tool has it open: worth waiting 2 s for
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Up to 1.14 "Output volume" scaled the voice and the soundboard once more, up to
    /// double. This works it into their own volumes, as far as those go, and lets the gate
    /// and the headphones follow, so that they do what they did. After the next save the
    /// file holds no output volume any more.
    /// </summary>
    private void FoldInMasterVolume()
    {
        foreach (var p in Profiles)
        {
            (p.MicGain, p.GateThresholdDb, _) = Fold(p.MicGain, p.GateThresholdDb, p.MasterVolume ?? 1f);
            p.MasterVolume = null;
        }

        float master = MasterVolume ?? 1f;
        MasterVolume = null;
        if (master == 1f) return;
        (MicGain, GateThresholdDb, float voiceChange) = Fold(MicGain, GateThresholdDb, master);
        float soundboard = Math.Min(SoundboardVolume * master, 1f);
        float soundChange = SoundboardVolume > 0 ? soundboard / SoundboardVolume : 1f;
        SoundboardVolume = soundboard;
        if (voiceChange > 0) MonitorVoiceVolume = Math.Min(MonitorVoiceVolume / voiceChange, 1.5f);
        if (soundChange > 0) MonitorSoundVolume = Math.Min(MonitorSoundVolume / soundChange, 1.5f);

        static (float Gain, float GateDb, float Change) Fold(float gain, float gateDb, float master)
        {
            float louder = Math.Min(gain * master, 2f);
            float change = gain > 0 ? louder / gain : 1f;
            // The gate comes after the mic volume.
            if (change != 1f && change > 0) gateDb = Math.Clamp(gateDb + 20f * MathF.Log10(change), -80f, -20f);
            return (louder, gateDb, change);
        }
    }

    /// <summary>
    /// Writes the settings, unless the file already holds exactly these. The
    /// new content goes to a temporary file first and then takes the place of
    /// the old one in a single step, so a crash or power cut leaves either the
    /// old settings or the new ones, never half a file. The previous save is
    /// kept as settings.json.bak. False when it could not be written; that
    /// should never take the app down.
    /// </summary>
    /// <param name="path">For tests; the default is settings.json in SettingsDir.</param>
    public bool Save(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            string json = JsonSerializer.Serialize(this, Indented);
            bool exists = File.Exists(path);
            if (exists && json == savedJson) return true;

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                file.Write(Encoding.UTF8.GetBytes(json));
                file.Flush(flushToDisk: true); // before the rename, or a power cut could leave it empty
            }
            if (exists && savedJson != null)
            {
                try { File.Copy(path, BackupPath(path), overwrite: true); } catch { /* the save matters more */ }
            }
            else if (exists)
            {
                // Never read successfully: if it cannot be copied either, it is not replaced.
                File.Copy(path, DamagedPath(path), overwrite: true);
            }
            File.Move(temp, path, overwrite: true);
            savedJson = json;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BackupPath(string path) => path + ".bak";

    private static string DamagedPath(string path) => System.IO.Path.ChangeExtension(path, ".damaged.json");
}
