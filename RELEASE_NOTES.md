### Downloads

- `MicFX-Setup-<version>.exe` - installer (Start Menu entry, uninstaller)
- `MicFX.exe` - portable single-file build
- `MicFX-<version>-win-x64.zip` - portable build, zipped, with the license files

The binaries are unsigned, so SmartScreen may warn on first run
(More info > Run anyway). In-app updates are not affected.

### Clearer voice, better noise removal

- New noise suppression engine, AI (best): DeepFilterNet3. It leaves much more
  of the voice and removes a little more noise. Measured on 6 voices in
  keyboard, mouse, vacuum and fan noise with SIGMOS, which predicts how
  listeners rate a recording from 1 to 5, 1.13.0 first: voice 3.48 and 4.03,
  noise 4.02 and 4.45, dropouts in the voice 3.81 and 4.31, overall 3.10 and
  3.55. Settings and profiles that used AI switch to it by themselves.
- It costs 10 ms more delay and more CPU: about 6% of a 2.1 GHz core for the
  whole chain, 2.7% before.
- It takes laughter and screams for noise more easily than the old engine, so
  that one runs next to it and speaks up for them. They are now cut about as
  rarely as before. Whispering is cut a little more often (7% of it, 4% before).
- The engine used until now is still there as AI light (RNNoise), for slower
  computers: about 2% of a core for the whole chain.
- "Silence between phrases" opens for noise much less often: 0.5% of the time
  in noise around speech with AI (best), 8% before. It keeps 99% of the speech.
- Spectral mode no longer takes soft sounds such as m, s and f for noise, and
  follows noise that changes while you speak. In loud vacuum and fan noise it
  cuts 1% and 8% of the voice too far, 32% and 19% before.
- Voice leveler: loud syllables no longer crackle. The old one folded peaks
  over when a syllable got loud quickly; the new one looks 5 ms ahead and turns
  down in time.
- Microphones that do not run at 48 kHz sound less dull: at 44.1 kHz the old
  conversion lost 3.5 dB at 12 kHz and 12 dB at 16 kHz, the new one nothing up
  to 18 kHz.
- No more small gaps every few minutes: the clocks of the mic and the output
  differ slightly, and MicFX now follows that instead of dropping audio.
- Noise gate: keeps word endings, and turns the mic down by 30 dB instead of
  muting it.
- Rumble below 80 Hz is removed before anything else, and a stereo mic becomes
  one voice channel.
- Equalizer: no clicks while a slider moves. The presets Warm, Bright & Clear,
  Cut The Mud and Bass Boost have new curves made for speech; choose a preset
  again to get them.
- The status line says when the mic itself is the limit: Bluetooth headsets send
  telephone quality while their microphone is in use.

The delay in the status line is higher than before for two reasons: the new
engine, and because it now also counts the audio that waits in the buffer.

**If your voice still sounds processed on Discord:** Discord runs its own noise
suppression (Krisp), echo cancellation and automatic gain control on top. Switch
them off in Voice & Video; keep echo cancellation if you use speakers. In
Windows, set the microphone's "Audio enhancements" to Off.

1.13.0 added the index and quality settings of the AI voice, 1.12.0 the AI voice
itself. Their notes are on the
[releases page](https://github.com/Norbertque/MicFX/releases).

### License

MicFX stays GPL-3.0-or-later, with an additional permission (GPLv3
section 7) to combine it with the NVIDIA CUDA and cuDNN libraries and with
ONNX Runtime. MicFX does not distribute either; both are downloaded on first
use. The DeepFilterNet3 weights that now come with MicFX are under the MIT
license. Details are in THIRD-PARTY-NOTICES.txt.

### First-time setup

1. Install [VB-Audio Virtual Cable](https://vb-audio.com/Cable/) (run as
   administrator, reboot).
2. In MicFX: select your microphone as input and "CABLE Input" as output,
   press Start.
3. In Discord/OBS: select "CABLE Output" as the microphone.

See the [README](https://github.com/Norbertque/MicFX#readme) for full
instructions and troubleshooting.
