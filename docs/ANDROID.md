# Benchmix for Android

*Started 2026-12-02. Milestone 1 of four is built. This file says what the phone app is, how it is
put together, how it is built on this PC, and what has and has not been proven about it.*

## What it is

A cut-and-splice editor for one song at a time, for an Android phone: open a song, cut it, move
the pieces, export it. It is its own app. It does not open or save the desktop's projects.

His request, 2026-12-02, verbatim: *"I don't need any features for actually mixing multiple songs
together, i'd do that on my computer - no need for key change, bpm change, etc."* and *"it can
basically just be a standalone app, no need to sync to projects within the benchmix desktop app."*
His list, verbatim:

1. Cut and splice wave forms.
2. add censorship to obscure foul language without having to go totally silent
3. file management via OneDrive
4. the tiny x crossfade we have on the desktop app that reduces pops when splicing to chunks together
5. snapping chunks together
6. looping chunks
7. copy/pasting chunks including multi-select
8. I need two audio tracks so I can easily drag splices out of the main track for experimentation
9. solo / muting of tracks including mixdown of only the solo'd tracks (and ends at last audible track)

So there is no tempo or pitch change, no EQ, no stem splitting and no tag writing on the phone. The
phone it is built for is a Galaxy A54 5G on Android 16. iOS may follow.

| Milestone | What it adds | State |
| --- | --- | --- |
| 1. One track | Open a song through the file picker, waveform, play and pause, playhead, zoom and scroll, split, delete, move with snapping, the crossfade at a splice, undo and redo, autosave, WAV export, a limiter switch, a self-check | built 2026-12-02 |
| 2. Two tracks | A second track, dragging clips between them, mute and solo, mixdown of what is audible, MP3 export, trimming a clip by its ends | not started |
| 3. Several at once | Multi-select, copy, cut, paste, repeat, looping | not started |
| 4. Censoring | Mark a range; reverse it or muffle it | not started |

## How it is put together

**The engine and the editing code are the desktop's own files.** Nothing about where a clip
lands, what a join is or how a splice is crossfaded was written a second time. The Android app
project compiles these by link:

| Linked into the app | Left out |
| --- | --- |
| `src/Benchmix.Engine` | `*.Windows.cs`, `Stems\`, `Analysis\TagWriter.cs` |
| `src/Benchmix.Core` | `*.Windows.cs` |
| `src/Benchmix.Mobile` | nothing |

**The desktop's project files did not change.** The desktop's .NET SDK is in Program Files and
has no Android workload; it cannot be given one without an admin prompt. Had Engine or Core been
made to build for two platforms in their own project files, `dotnet test` would have stopped
building. So `src/Benchmix.Android` is not in `Benchmix.slnx`, and is built with a private SDK.

**Windows-only code is in files named `*.Windows.cs`**, moved there unchanged on 2026-12-02. The
classes they belong to became `partial`. The phone supplies the other half of each, in
`src/Benchmix.Android/Platform`:

| Class | Windows half | Phone half |
| --- | --- | --- |
| `AudioClip` | opens a file with the WAV reader or Media Foundation | the same WAV reader; anything else through `MediaCodecStream` (MediaExtractor and MediaCodec) |
| `IOutputDevices` | `WasapiDevices` | `AndroidOutput`, one AudioTrack |
| `PlaybackEngine` | the default output, and a device list | none: the output is always given |
| `Renderer` | Windows' MP3 encoder | refuses for now; LAME at milestone 2 |
| `ProjectSession` | stem splitting | none |

Everything after a file is open — folding to stereo, converting the rate, collecting the samples,
mixing, the limiter, writing a WAV — is the one shared code.

**The stretcher.** `TrackVoice.cs` names the stretcher's type. The phone build has no stretcher
package, so `Platform/StretchUnavailable.cs` carries the name and throws if it is ever used. It is
never reached: a track at tempo 1.0 and pitch 0, which is all the phone sets, is copied straight
through (`TrackVoice.IsUnprocessed`).

**The one package** in the phone build is NAudio.Core (MIT): wave formats, the WAV reader and
writer, the load-time resampler. NAudio.Wasapi, the stretcher, ONNX Runtime and TagLib are out.

**`src/Benchmix.Mobile` is the phone's editing logic**, with no Android types in it:

| File | What it is |
| --- | --- |
| `PhoneEditor.cs` | One project: what is selected, the undo history, when to save. The phone's counterpart of the desktop's view-model. It changes the project only through `TimelineEditor`, `SectionMove`, `SectionSelection`, `UndoStack` and `ProjectStore`. |
| `TimelineGestures.cs` | What a touch means: tap, hold, drag, pinch, flick. No screen and no clock in it. |
| `Viewport.cs` | Zoom and scroll arithmetic. |
| `WaveColumns.cs` | A clip's waveform, column by column: from the peak envelope when zoomed out, from the samples when zoomed in. |
| `ProjectLibrary.cs` | The projects kept on the phone, one folder each. |
| `SelfCheck.cs` | The measurements the app makes of itself. |

It targets the desktop's framework so that `tests/Benchmix.Mobile.Tests` runs it against the
desktop's engine as part of `dotnet test`. The Android build compiling the same files is what
keeps Windows-only calls out of them.

**No namespace may be called `Benchmix.Android`.** Inside `Benchmix.*` it would hide the
platform's own `Android` namespace from every linked file. The app's code is `Benchmix.Phone`.

**Sample rate.** A project takes its first song's rate and keeps it; every position is counted in
those frames. The AudioTrack is opened at that rate and Android converts if the speaker or the
headphones run at another. An export is never converted.

**What is heard runs behind what the engine has handed over**, by what the AudioTrack holds: 96 to
183 ms on the test phone, over four runs. The desktop's output holds 30 ms and ignores it; the phone cannot. So the
playhead is drawn at the engine's position less that latency (`PhoneEditor.PlayheadSeconds`), and
Pause drops what the track still holds and puts the engine back on the heard frame
(`PhoneEditor.Pause`). Play drops the queued silence first, so the song starts when the button is
pressed.

## Touch

One finger on the ruler moves the playhead. One finger on the tracks scrolls. Press and hold picks
a clip up. Two fingers zoom. **A clip never moves without a hold**: the same finger scrolls, and a
scroll that knocked a clip out of place would also trim what it landed on, for good.

| Action | On the phone | Milestone |
| --- | --- | --- |
| Play, pause | ▶ button. Pause stops where the playhead is. ↩ goes back to where play started. | 1 |
| Playhead | Tap or drag on the ruler. Double-tap the ruler or a track to play from there. | 1 |
| Scroll | One finger along the tracks; a flick coasts. | 1 |
| Zoom | Pinch, or the − and + buttons, which zoom about the playhead. Fit shows the whole song. | 1 |
| Select | Tap a clip. Tap a gap to clear. | 1 |
| Move | Press and hold a clip until the phone ticks, then drag. Held at the screen's edge, the timeline scrolls under it. | 1 |
| Snap | On by default: to clip edges, and to the playhead when stopped. A line shows and the phone ticks. The Snap button turns it off. | 1 |
| Split | Split button: cuts the clip under the playhead. | 1 |
| Delete | Delete button. The gap stays. | 1 |
| Undo, redo | ↶ ↷. The line under the title says what Undo would take back. | 1 |
| Export, limiter, self-check | The ⋮ menu. | 1 |

The − and + buttons are there because a pinch could not be tried before the app was on a real
phone, and without a way to zoom no cut can be placed. The buttons sit in two rows when the phone
is upright and one when it is on its side.

The snap radius is 14 dp, wider than the desktop's 10 px: a finger covers what it is aiming at.
Core measures "near" in a mouse's pixels, so `PhoneEditor.SnapFor` hands it a scaled zoom rather
than changing Core. The hold delay and the touch slop are the phone's own settings.

The desktop's rules hold, because the code is the desktop's: nothing ripples, a clip dropped onto
another trims what it covers for good, a split left alone changes no sample, and a butt join is
crossfaded over the incoming clip's first 5 ms, drawn as an X.

## On the phone

- **Projects live in the app's own storage**, one folder each: the project file, its dated
  versions, and the app's copy of the song. The song is copied in because a file picked from
  OneDrive is lent once, for reading; the copy is what lets the project open again, offline. The
  original is never written to. Deleting a project deletes the copy, not the original.
- **It saves by itself** two seconds after an edit, and at once when the app is left. A dated
  version is kept when the newest is ten minutes old, forty kept: `ProjectStore`'s rules, the
  desktop's. The zoom, scroll and playhead are kept beside the project in a `.view` file.
- **It asks for no permissions and cannot use the network.** Songs come in and exports go out
  through Android's own file picker, which shows OneDrive beside the phone's storage.
- **Leaving the app pauses playback.** So does pulling headphones out, and another app taking the
  sound.
- **Export** offers the desktop Render box's WAV types in its order, 32-bit float first, and
  remembers the last one used. It ends two seconds after the last clip that can be heard, as on
  the desktop.

## Building it

Everything the build needs is in one folder outside the repository, by default
`%USERPROFILE%\Benchmix-Android-Tools` (set `BENCHMIX_ANDROID_TOOLS` to move it). Nothing is
installed into Windows and nothing is added to PATH.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\android\setup-tools.ps1 -AcceptAndroidSdkLicence -WithEmulator
powershell -ExecutionPolicy Bypass -File scripts\android\build-apk.ps1 -Version 2026.12.02
```

| Script | What it does |
| --- | --- |
| `setup-tools.ps1` | Downloads, checks and unpacks a private .NET SDK with the Android workload, Microsoft's OpenJDK, and the Android SDK. `-AcceptAndroidSdkLicence` is the owner's yes to Google's licence, not the script's. |
| `build-apk.ps1` | Builds one APK for the phone (arm64) and the test phone (x64), always from clean, signs it, verifies the signature, and fails if this machine's user folder is anywhere in it. |
| `make-fixtures.ps1` | Makes the MP3 of a known tone that the self-check measures the phone's decoder with. |
| `phone-start.ps1`, `phone-stop.ps1` | The hidden test phone: an Android 16 emulator with no window and no sound. |
| `phone-run.ps1` | Installs an APK on it, starts it, prints its log. `-SelfCheck` runs the app's self-check and exits 0 only on PASS. |
| `phone-check.ps1` | Drives the app through real touches and the real file picker, and compares the exported file with the song. |

**The signing key** is made by `build-apk.ps1` the first time and kept in the tools folder, under
`signing\`, with its password in a file beside it. Neither is in git and neither is printed. Every
build is signed with it, so each installs over the last and the phone's projects are kept. Without
that folder a new build can only be installed after removing the app.

**Always from clean.** A build on top of an earlier one can keep the old table of which C#
methods Android may call. The app then dies at start with *No implementation found for ...
n_onCreate*, and nothing in the build says so (found 2026-12-02).

**The test phone is kept apart from any other emulator on the PC.** Its ports (5600, 5601) are
outside the range adb scans by itself, and it talks to its own adb server on port 5038 with
scanning and network discovery off. Another project's scripts on this PC address "the one
emulator" on adb's defaults and would break if they could see two; `phone-start.ps1` checks from
outside, by which process holds which connection, that they cannot. Never run an adb command
against port 5037 from these scripts.

## What is proven, and how

**On the PC, `dotnet test`**: `tests/Benchmix.Mobile.Tests` runs the phone's logic against the
desktop's engine. Positions are compared in whole frames with `==`. Gestures are fed as touches
with their times, through `TimelineGestures`, not as calls to the methods behind them.

**On the hidden test phone, the app's self-check** (`phone-run.ps1 -SelfCheck`), and on the real
phone from the ⋮ menu. Six measurements, silent:

| Check | What it measures |
| --- | --- |
| A song comes through unchanged | A WAV whose left channel is its own position is decoded, mixed and written; every sample must be the one that went in, with `==`. |
| A split left alone changes nothing | The same, cut in three places: the file must be the same byte for byte. |
| A splice is crossfaded | A 431 Hz tone with 0.7 s removed and the rest dragged back until it snaps: the largest step at the join against the largest in the steady tone. |
| It saves by itself and reopens | An edit is not on disk before two seconds and is after; the project reopens with it; a version is kept. |
| An MP3 decodes as it should | A known tone as an MP3, through the phone's decoder: its length, where the tone starts, its level and its pitch. |
| Sound keeps time and pause holds | With the master at zero: frames played against wall time, dropouts, where Pause lands, and whether ↩ returns to the very frame play started on. |

**On the hidden test phone, `phone-check.ps1`**: the system file picker, the buttons and the
timeline, through Android's own input. Its last check pulls the exported WAV back to the PC and
compares it with the song, sample for sample.

The numbers are in `docs/VERIFICATION.md`.

## Not proven

- **Nobody has heard anything.** Every claim here is a measurement. The test phone has no sound
  hardware at all, and the real phone had not run the app when this was written.
- **The test phone is not the real phone.** It is an emulator with an Intel processor; the phone's
  is ARM. The engine's hand-offs between threads were written and tested on Intel. The self-check
  measures playback on whatever it runs on, and anything subtler stays unproven.
- **OneDrive's side of the file picker** has not been tried. The picker is Android's; whether
  OneDrive lets a file be saved into it from there is found on the real phone.
- **The two-finger zoom** is tested as touches on the PC, never on a device: Android's input tool
  has one finger.
- **How the gestures feel**, the hold delay, the snap radius: a proposal until a hand has tried it.
- **A real song's MP3 or M4A.** The decoder is measured on a generated tone.
- **A long file.** A song is held decoded in memory, about 21 MB a minute. The app refuses a file
  over 20 minutes (`SongProbe.LongestMinutes`); nothing has measured where the phone's real limit is.
- **Bluetooth.** The latency the playhead allows for is read from the AudioTrack; whether it
  includes a headset's own delay is not known.
