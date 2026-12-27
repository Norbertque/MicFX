### Downloads

- `MicFX-Setup-<version>.exe` - installer (Start Menu entry, uninstaller)
- `MicFX.exe` - portable single-file build
- `MicFX-<version>-win-x64.zip` - portable build, zipped, with the license files

The binaries are unsigned, so SmartScreen may warn on first run
(More info > Run anyway). In-app updates are not affected.

### New in 1.15.0: each mic has its own settings, and one volume

**Two mics, two sets of settings.** The mic and the "Auto-switch to" mic each
have their own mic volume, noise suppression, silence between phrases, noise
gate, voice leveler, equalizer and AI voice. When MicFX switches mics, the
settings change with it, before the new mic is heard.

- The controls belong to the mic that is running, marked with a green dot under
  DEVICES. What you change stays with that mic.
- Next to each mic is a box to give it a profile, also while it is not running.
  The profile box at the top and in the tray menu is for the running mic.
- After the update both mics start with your current settings.
- If you use the AI voice with one mic only, your real voice goes out on the
  other. If the two use different voices, you are muted for a few seconds after
  a switch while the other voice loads.

**One volume.** "Mic gain" and "Output volume" multiplied to four times the
level. There is one "Mic volume" now, and the soundboard has its own. An old
output volume other than 100% is worked into both, as far as the sliders go.

**Protection for the people listening.** When your voice and the soundboard
together get too loud, for example when you shout with everything turned up,
MicFX turns them down by itself and the output meter goes red. Normal speech
at 100% is left alone, and there is no added delay. The first moment of a sudden
shout can still get through louder.

### Fixed in 1.14.2

- MicFX could close without a message when the mic was lost: if Windows
  answered with an error while the mic's stream was being closed, as can happen
  after unplugging a USB mic, the audio library let that error end the whole
  program. MicFX now records with its own code, which reports the error, and
  continues when the mic is back.
  The sound and the delay are unchanged.
- The status line says when the Windows audio service is not running, instead
  of claiming that the mic is unplugged, and names common device errors instead
  of showing their number.

### New in 1.14.1: fewer dropouts, and a mic that comes back

- MicFX notices when the mic's stream ends (unplugged, format changed, taken
  over by another app) and opens it again, moves to the other mic, or waits for
  it. Before, it went on saying "Running" and sent silence. The same goes for a
  lost output, for example after sleep, and for a virtual cable that is not
  there yet when MicFX starts with Windows.
- Soundboard clips are decoded ahead on their own thread, so a slow disk or the
  start of an MP3 no longer interrupts your voice, and a damaged file no longer
  stops the audio. Looped clips have no click at the seam.
- "Lowest" latency gets exclusive access to the mic. It never did before,
  because of a bug in the audio library. If the mic does not deliver properly
  that way, MicFX goes back to shared mode by itself.
- Settings are saved two seconds after a change, not only on exit, and a crash
  can no longer leave a half-written file. The previous version is kept as a
  backup.
- Meters and spectrum are drawn only while you can see them, and the window
  appears before the audio devices are opened.

### AI voice

- While AI voice is ticked, your real voice does not go out: not at start-up,
  not during downloads, and not when the model is missing or fails. You are
  muted instead, and MicFX says why.
- A model that stops while running is loaded again once by itself.
- Changes made while a model loads are no longer ignored.
- A profile no longer uses the index file of another profile's voice.

### If you come from 1.13.0

1.14.0 brought the new noise suppression engine and the clearer voice; its
notes are on the [releases page](https://github.com/Norbertque/MicFX/releases).
Choose your equalizer preset again to get its new curve.

**If your voice sounds processed on Discord:** Discord runs its own noise
suppression (Krisp), echo cancellation and automatic gain control on top. Switch
them off in Voice & Video; keep echo cancellation if you use speakers. In
Windows, set the microphone's "Audio enhancements" to Off.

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
