using MicFX.Audio;

namespace MicFX.Models;

/// <summary>The two mic choices in the window.</summary>
public enum MicChoice
{
    /// <summary>"Microphone".</summary>
    Main,

    /// <summary>"Auto-switch to": takes over while it has audio.</summary>
    AutoSwitch,
}

/// <summary>
/// Gives each of the two mics its own sound: volume, clean-up, EQ and AI voice,
/// everything a <see cref="Profile"/> holds.
///
/// The controls in the window always belong to one of them, the live one. That
/// is the mic that is running, or that ran last. When the other one takes over,
/// what the controls show is put away for the first and the other's settings are
/// shown instead. Either mic can be given a profile at any time: that copies the
/// profile's settings, and later changes stay with the mic until the profile is
/// saved.
///
/// The settings belong to the choice, not to the device picked for it, so
/// another headset in the same place finds them again.
/// </summary>
public sealed class MicSettings
{
    private readonly AppSettings settings;
    private readonly Func<Profile> read;
    private readonly Action<Profile, bool> show;

    /// <param name="read">What the window's controls are set to.</param>
    /// <param name="show">
    /// Sets the controls, and with them the engine. The second argument tells whether the
    /// user has just asked for it; otherwise it must not open dialogs.
    /// </param>
    public MicSettings(AppSettings settings, Func<Profile> read, Action<Profile, bool> show)
    {
        this.settings = settings;
        this.read = read;
        this.show = show;
    }

    /// <summary>The mic the window's controls belong to.</summary>
    public MicChoice Live => settings.AutoSwitchMicLive ? MicChoice.AutoSwitch : MicChoice.Main;

    /// <summary>The profile a mic was given, "" for none.</summary>
    public string ProfileOf(MicChoice mic) => Stored(mic).Name;

    /// <summary>
    /// Call once when the window shows the loaded settings. The first time, with settings
    /// from before 1.15, both mics start with those.
    /// </summary>
    public void Start()
    {
        string name = Known(settings.ActiveProfile);
        Store(Live, read().Copy(name));
        settings.MainMicSound ??= Stored(Live).Copy(name);
        settings.MainMicSound.Name = Known(settings.MainMicSound.Name);
        if (settings.AutoSwitchMicSound != null)
            settings.AutoSwitchMicSound.Name = Known(settings.AutoSwitchMicSound.Name);
        else if (settings.PreferredInputDeviceId != null)
            AddAutoSwitchMic();
    }

    /// <summary>Puts away what the controls show, for saving.</summary>
    public void Keep()
    {
        Store(Live, read().Copy(ProfileOf(Live)));
        settings.ActiveProfile = ProfileOf(Live) is { Length: > 0 } name ? name : null;
    }

    /// <summary>An auto-switch mic was picked. The first one starts with a copy of the main mic's settings.</summary>
    public void AddAutoSwitchMic()
    {
        if (settings.AutoSwitchMicSound != null) return;
        Keep();
        settings.AutoSwitchMicSound = Stored(MicChoice.Main).Copy(ProfileOf(MicChoice.Main));
    }

    /// <summary>
    /// This mic is about to run: shows its settings unless they are shown already.
    /// The other mic must have stopped, or it would be heard with them.
    /// </summary>
    public void SwitchTo(MicChoice mic)
    {
        if (mic == Live) return;
        if (mic == MicChoice.AutoSwitch) AddAutoSwitchMic();
        Keep();
        settings.AutoSwitchMicLive = mic == MicChoice.AutoSwitch;
        show(Stored(mic), false);
        Keep();
    }

    /// <summary>Gives a mic a profile. With "" its settings stay as they are, without a name.</summary>
    public void Choose(MicChoice mic, string profile)
    {
        if (mic == MicChoice.AutoSwitch) AddAutoSwitchMic();
        Keep();
        if (Find(profile) is not { } chosen)
        {
            Stored(mic).Name = "";
        }
        else
        {
            Store(mic, WithAiVoiceOf(chosen, Stored(mic)));
            if (mic == Live) show(chosen, true);
        }
        Keep();
    }

    /// <summary>
    /// Saves what the controls show as a profile, new or not, which the live mic has from
    /// then on. The other mic follows if it has the same profile and was not changed since.
    /// </summary>
    public void Save(string name)
    {
        var profile = read().Copy(name);
        var other = Live == MicChoice.Main ? settings.AutoSwitchMicSound : settings.MainMicSound;
        if (Find(name) is { } old)
        {
            if (other?.Name == name && SoundsLike(other, old))
                Store(Live == MicChoice.Main ? MicChoice.AutoSwitch : MicChoice.Main, profile.Copy(name));
            settings.Profiles[settings.Profiles.IndexOf(old)] = profile;
        }
        else
        {
            settings.Profiles.Add(profile);
        }
        Store(Live, profile.Copy(name));
        Keep();
    }

    /// <summary>Deletes a profile. The mics that had it keep their settings.</summary>
    public void Delete(string name)
    {
        settings.Profiles.RemoveAll(p => p.Name == name);
        if (settings.MainMicSound?.Name == name) settings.MainMicSound.Name = "";
        if (settings.AutoSwitchMicSound?.Name == name) settings.AutoSwitchMicSound.Name = "";
        Keep();
    }

    private Profile? Find(string? name) =>
        string.IsNullOrEmpty(name) ? null : settings.Profiles.FirstOrDefault(p => p.Name == name);

    private string Known(string? name) => Find(name)?.Name ?? "";

    private Profile Stored(MicChoice mic) =>
        (mic == MicChoice.AutoSwitch ? settings.AutoSwitchMicSound : null) ?? settings.MainMicSound ?? new Profile();

    private void Store(MicChoice mic, Profile sound)
    {
        if (mic == MicChoice.AutoSwitch) settings.AutoSwitchMicSound = sound;
        else settings.MainMicSound = sound;
    }

    /// <summary>
    /// A copy of the profile. What old profiles do not say about the AI voice stays as the mic
    /// has it, by the rules of AiVoiceController.ApplyProfileAsync.
    /// </summary>
    private static Profile WithAiVoiceOf(Profile profile, Profile mic)
    {
        var copy = profile.Copy(profile.Name);
        copy.AiVoiceEnabled ??= mic.AiVoiceEnabled;
        copy.AiVoicePitch ??= mic.AiVoicePitch;
        copy.AiVoiceIndexRate ??= mic.AiVoiceIndexRate;
        if (string.IsNullOrEmpty(copy.AiVoiceModelPath))
        {
            copy.AiVoiceModelPath = mic.AiVoiceModelPath;
            copy.AiVoiceIndexPath = mic.AiVoiceIndexPath;
        }
        else if (copy.AiVoiceIndexPath == null)
        {
            copy.AiVoiceIndexPath = SamePath(copy.AiVoiceModelPath, mic.AiVoiceModelPath) ? mic.AiVoiceIndexPath : "";
        }
        return copy;
    }

    /// <summary>Whether a mic still has the settings of a profile.</summary>
    private static bool SoundsLike(Profile mic, Profile profile)
    {
        var asGiven = WithAiVoiceOf(profile, mic);
        return Same(mic.MicGain, asGiven.MicGain)
               && mic.GateEnabled == asGiven.GateEnabled && Same(mic.GateThresholdDb, asGiven.GateThresholdDb)
               && mic.DenoiseEnabled == asGiven.DenoiseEnabled && mic.DenoiseMode == asGiven.DenoiseMode
               && Same(mic.DenoiseStrengthDb, asGiven.DenoiseStrengthDb) && Same(mic.AiMaxReductionDb, asGiven.AiMaxReductionDb)
               && mic.VoiceGateEnabled == asGiven.VoiceGateEnabled
               && mic.CompressorEnabled == asGiven.CompressorEnabled && Same(mic.CompressorAmount, asGiven.CompressorAmount)
               && EqualizerSampleProvider.MapGains(asGiven.EqGainsDb, mic.EqGainsDb.Length).Zip(mic.EqGainsDb).All(g => Same(g.First, g.Second))
               && mic.AiVoiceEnabled == asGiven.AiVoiceEnabled
               && SamePath(mic.AiVoiceModelPath, asGiven.AiVoiceModelPath) && SamePath(mic.AiVoiceIndexPath, asGiven.AiVoiceIndexPath)
               && Same(mic.AiVoicePitch ?? 0, asGiven.AiVoicePitch ?? 0) && Same(mic.AiVoiceIndexRate ?? 0, asGiven.AiVoiceIndexRate ?? 0);
    }

    private static bool Same(float a, float b) => Math.Abs(a - b) < 0.001f;

    private static bool SamePath(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
}
