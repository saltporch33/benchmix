# Benchmix for Android

*Started 2026-12-02. All four milestones are built (4 on 2026-12-17), for phones and tablets. This file says what the phone app is,
how it is put together, how it is built on this PC, and what has and has not been proven about it.*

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
phone it is built for is his own, on Android 16. iOS may follow.

| Milestone | What it adds | State |
| --- | --- | --- |
| 1. One track | Open a song through the file picker, waveform, play and pause, playhead, zoom and scroll, split, delete, move with snapping, the crossfade at a splice, undo and redo, autosave, WAV export, a limiter switch, a self-check | built 2026-12-02; tried on his phone 2026-12-05 |
| 2. Two tracks | A second track, dragging clips between them, mute and solo, mixdown of what is audible, MP3 export, trimming a clip by its ends; and the fixes from his report on milestone 1 | built 2026-12-05 |
| 3. Several at once | Select several, copy, cut, paste, repeat, looping, carrying several with one hold | built 2026-12-17 |
| 4. Censoring | A clip's words reversed or muffled, and put back; and tablets (below) | built 2026-12-17 |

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
| `AudioClip` | opens a file with the WAV reader or Media Foundation | the same WAV reader; anything else through `MediaCodecStream` (MediaExtractor and MediaCodec) the first time, and from its decoded copy after that (`DecodedCopy`) |
| `IOutputDevices` | `WasapiDevices` | `AndroidOutput`, one AudioTrack |
| `PlaybackEngine` | the default output, and a device list | none: the output is always given |
| `Renderer` | Windows' MP3 encoder | LAME (`Platform/Lame.cs`), since 2026-12-05 |
| `ProjectSession` | stem splitting | none |

Everything after a file is open — folding to stereo, converting the rate, collecting the samples,
mixing, the limiter, writing a WAV — is the one shared code.

**The stretcher.** `TrackVoice.cs` names the stretcher's type. The phone build has no stretcher
package, so `Platform/StretchUnavailable.cs` carries the name and throws if it is ever used. It is
never reached: a track at tempo 1.0 and pitch 0, which is all the phone sets, is copied straight
through (`TrackVoice.IsUnprocessed`).

**The one package** in the phone build is NAudio.Core (MIT): wave formats, the WAV reader and
writer, the load-time resampler. NAudio.Wasapi, the stretcher, ONNX Runtime and TagLib are out.
**The one native library** is LAME's encoder, `libmp3lame.so` (3.100, LGPL), built from its
official source by `scripts/android/build-lame.ps1` and packed beside the app; see below.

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

From the top: the **overview** (the whole song in a strip), the ruler, then the two tracks, each
with a header holding its M, its S and its name. One finger on the overview or the ruler moves the
playhead. One finger on the tracks scrolls. Press and hold picks a clip up. Two fingers zoom. **A
clip never moves without a hold**, and a clip's end only by the handle of a clip already selected:
the same finger scrolls, and a scroll that knocked a clip out of place would also trim what it
landed on, for good.

| Action | On the phone | Milestone |
| --- | --- | --- |
| Play, pause | ▶ button. Pause stops where the playhead is. ↩ goes back to where play started; tapped again there, to 0:00. | 1; 0:00 from 2 |
| Playhead | Tap or drag on the ruler. Double-tap the ruler or a track to play from there. | 1 |
| Get about the song | Touch or drag the overview: the playhead goes to that moment and it comes to the middle of the screen, at the zoom there is. Double-tap it to play from there. | 2 |
| Scroll | One finger along the tracks; a flick coasts. | 1 |
| Zoom | Pinch, or the − and + buttons, which zoom about the playhead. Fit shows the whole song. | 1 |
| Select | Tap a clip. Tap a gap to clear. | 1 |
| Move | Press and hold a clip until the phone ticks, then drag, onto the other track too. Held at the screen's edge, the timeline scrolls under it. | 1; the other track from 2 |
| Trim | Tap a clip: a handle shows at each end. Drag one. It snaps like a move, and stops at the clip beside it. | 2 |
| Mute, solo | M and S on a track's header. S on the other track moves the solo there; S again ends it. | 2 |
| Snap | On by default: to clip edges, and to the playhead when stopped. A line shows and the phone ticks. The Snap button turns it off. | 1 |
| Split | Split button: cuts the clip under the playhead. | 1 |
| Delete | Delete button. The gap stays. | 1 |
| Undo, redo | ↶ ↷. The line under the title says what Undo would take back. | 1 |
| Export, limiter, self-check | The ⋮ menu. After an export: OneDrive, another app, or a folder on the phone. | 1; the choice from 2 |
| Select several | **Select** (lit while on): a tap adds a clip or takes it out; a tap in a gap only picks the track. Off again, the selection stays and a tap is a plain tap. | 3 |
| Copy, Cut | **Copy** holds what is selected; **Cut** holds it and takes it out, the gaps left. Several are held as they lie, on one track or both. | 3 |
| Paste | **Paste**: what was held, at the playhead, on the track last touched (it has a blue bar down its left edge). It overwrites what is under it; several each clear only their own span. Clips held off both tracks go onto the top track, keeping their rows; on the lower one Paste says so and does nothing. What lands is selected. Dim until something is held. | 3 |
| Repeat | **Repeat**: a copy of the selection straight after it, on its very last frame, crossfaded. The copy is selected, so pressing again walks the loop along. | 3 |
| Loop | **Loop** (lit while on): the selected clip's handles move to the outer ends of the loop it is in, drawn green, and dragging one repeats the clip — out for more, back for fewer. In whole repeats with Snap on; with Snap off it stops where it is let go and the last repeat is cut part-way. The edge between two repeats is not a handle. | 3 |
| Censor | Split either side of the word, tap the clip, **Censor**: *Reverse* (the song's own words played backwards), *Muffle* (as if through a wall), or *Put the words back*. On several selected clips at once; one undo step. A censored clip is washed red and says how. | 4 |
| Carry several | Press and hold one of several selected clips: they all go, by the same frames. On one track they can go onto the other; across both they stay on theirs. With Select on, holding a clip not yet selected adds it first. | 3 |

The − and + buttons are there because a pinch could not be tried before the app was on a real
phone, and without a way to zoom no cut can be placed. The buttons come in three rows —
▶ ↩ Split Delete Repeat; Select Copy Cut Paste Censor; Snap Loop − + Fit — set side by side as far
as they fit across the window: one line on a tablet on its side, two on a tablet upright (the
first two rows, then the third), three on a phone upright. A phone on its side keeps them in one
line, which scrolls sideways where it does not fit: there, height is what is short.

**Phones and tablets** (his words, 2026-12-17: *"should be phone and tablet friendly."*). The app
turns with the screen without starting again, and lays itself out by the room it has: the two
lanes share all of the height left over, thinner on a phone on its side, so both tracks always
show (the timeline does not scroll up and down; until 1.2.0 a lane was never under 110 dp, which
put track 2 below the screen on a phone on its side), and the button rows go side by side as far
as they fit across. Checked on a hidden tablet as well as the
hidden phone: `phone-start.ps1 -Tablet` (2560 x 1600 at 320 dpi, 1280 x 800 dp), and
`phone-check.ps1 -Rotation 0` and `-Rotation 1` for its two ways up.

**Censoring** (milestone 4; his list: *"add censorship to obscure foul language without having to
go totally silent"*). A clip is censored by writing its stretch of the song, reversed or muffled,
to a file of its own in the project's `censored` folder, with a `.json` beside it saying which song
and which frames it came from, and pointing the clip at that file, as a clip pasted from another
song points at that song (`Censor`, `PhoneEditor.CensorSelectionAsync`). So Engine and Core are
unchanged, preview and export are the one signal path, and a censored clip splits, moves, copies
and loops like any other. The file carries 0.25 s of the same treatment either side, so the
crossfade out of a censored clip fades from more of it, not from silence. The muffle is a
fourth-order Butterworth low-pass at 350 Hz. A clip censored the other way is redone from the
song, never from the censored sound, and *Put the words back* is positional: half of a reversed
clip put back plays that half's own words. Censoring is refused past 30 s: it is for a word or a
line. The files in `censored` are not strays; an undone censor leaves its file, which costs a few
hundred KB.

**Milestone 3 is the desktop's code, again.** Copy and Paste of one clip are `Piece` and
`TimelineEditor.Paste`, of several `SectionSelection.Copy` and `Paste`; Repeat is
`TimelineEditor.Duplicate` or `SectionSelection.Repeat`; carrying several is `GroupMove`; Loop is
`LoopDrag` and `LoopRun`. So the desktop's rules hold: a pasted group clears only under its own
clips (a pasted stretch, which the phone does not have, would clear all of it); a repeat starts on
the exact frame the clip ends, a butt join with its X; a loop's repeats are ordinary clips. Snap
off is the phone's Ctrl for a loop, as for a move. The clipboard lives as long as the project is
open; it is not shared between projects, each of which has its own copy of its song.

The snap radius is 14 dp, wider than the desktop's 10 px: a finger covers what it is aiming at.
Core measures "near" in a mouse's pixels, so `PhoneEditor.SnapFor` hands it a scaled zoom rather
than changing Core. The hold delay and the touch slop are the phone's own settings.

The desktop's rules hold, because the code is the desktop's: nothing ripples, a clip dropped onto
another trims what it covers for good, a split left alone changes no sample, and a butt join is
crossfaded over the incoming clip's first 5 ms, drawn as an X. A trim is `SectionTrim`, the
desktop's: it never eats into the clip beside it. Mute and solo are `ProjectSession`'s; S is a
plain click on the desktop's S (only that track), since there is no Ctrl.

**While playing, the view turns a page when the playhead reaches the right-hand edge**, and leaves
alone a scroll, a zoom or the overview (2026-12-05; `Viewport.Follow`). Until then every frame
pulled the view back to the playhead, so nothing could be looked at while listening. It follows
again once the playhead is back on screen.

## On the phone

- **Projects live in the app's own storage**, one folder each: the project file, its dated
  versions, and the app's copy of the song. The song is copied in because a file picked from
  OneDrive is lent once, for reading; the copy is what lets the project open again, offline. The
  original is never written to. Deleting a project deletes the copy, not the original.
- **It saves by itself** two seconds after an edit, and at once when the app is left. A dated
  version is kept when the newest is ten minutes old, forty kept: `ProjectStore`'s rules, the
  desktop's. The zoom, scroll and playhead are kept beside the project in a `.view` file.
- **It asks for no permissions and cannot use the network.** Songs come in through Android's own
  file picker, which shows OneDrive beside the phone's storage.
- **Exports go out by being sent to another app** (2026-12-05). His report on milestone 1: the
  Save box showed the phone's folders and never OneDrive; OneDrive's app does not offer itself as
  a place to save into, only to send to. So after an export the app asks: **OneDrive** (the export
  is sent to the OneDrive app, which asks which folder it goes in), **Other app** (Android's share
  sheet), or **Save on phone** (the Save box, as before). Another app reads the file through
  `Platform/ExportProvider.cs`, a provider that is not exported and serves only the newest export,
  read-only, to an app it was sent to. Only the newest export is kept (in the app's cache), so ⋮ can
  offer to send it again.
- **A song opens fast after the first time** (2026-12-05): its decoded copy, a WAV of exactly what
  the decoder made of it, is written beside the song in the project's folder
  (`<song>.decoded.wav`) and read instead of decoding again. It roughly doubles a project's size
  (about 10 MB a minute at 16-bit); deleting the project deletes it.
- **An MP3 is decoded many frames to a packet** (2026-12-05). Since Android 10 decoders run in a
  process of their own and take one packet at a time, so one 26 ms frame a packet meant a round
  trip per frame: a four-minute MP3 took about twenty seconds to open on his phone. 48 frames a
  packet made the test phone's decoding 35 to 205 times real time (it varies run to run there),
  from 7, and a four-minute MP3 opened in 2.9 s there. Before that, each file
  is tried: its first twelve frames are decoded fed one a packet and then all in one, and the
  second must give as much sound as the first, or the file is fed a frame at a time as before
  (`MediaCodecStream.TakesSeveralFrames`). Like with like, because a decoder holds back a
  different amount at the start of different files. A decode that still comes back short is not
  kept as a copy.
- **Leaving the app pauses playback.** So does pulling headphones out, and another app taking the
  sound.
- **Export** offers the desktop Render box's types in its order, 32-bit float first and MP3
  fourth, and remembers the last one used. It holds what can be heard and ends two seconds after
  the last clip that can be heard, as on the desktop: a muted track, or one silenced by a solo, is
  left out, and the status line says so.
- **Two tracks, always** (2026-12-05). The song's, and "Track 2", empty, for clips dragged out of
  the song. A project made before milestone 2 gets its second track when it is opened; that is not
  an edit and leaves no undo step. A clip carried onto the empty track takes the song's settings
  with it (`TimelineEditor.Adopt`), as on the desktop.

### The MP3 encoder

LAME 3.100, the current release, from lame.sourceforge.io, under the GNU Library General Public
License, version 2 or later. `scripts/android/build-lame.ps1` downloads the official source,
checks it against the SHA-1 SourceForge lists, unpacks it in a folder of its own, and compiles
`libmp3lame` with the NDK's clang for arm64 and x86_64 (LAME's configure is not run: its few
settings are written as `config.h` by the script). Nothing of LAME is in git. The library is
packed in the APK unchanged, as its own file; the About box carries the notice and where the
source is.

It is fed the mix exactly as the WAV export pulls it (`Renderer.GraphSource`), as float: 320 kbps
constant, joint stereo, LAME's quality 2, no ID3 tag. LAME writes its own header frame, so a player
that reads it can drop the encoder's delay and padding: Android's own decoder does (measured: 0 ms
late, 0 ms longer); Windows' does not.

## Version numbers

From 2026-12-17 a release is named by a three-part number, the same on every platform: the first
number for an overhaul, the second for new features, the third for fixes, and "beta" while it is
being tried out (`1.1.0-beta` in the APK, shown as "1.1.0 beta"). The PC's v2026.10.29.7 is the 1.0
line; the phone's milestone 3 is the first numbered release, 1.1.0 beta; milestone 4 with tablets
is 1.2.0 beta. The dated releases keep
their names. The version code Android compares is still the build's date and build of the day
(`yyMMddNN`), so it keeps climbing past the dated builds' and each APK installs over the last.

## Building it

Everything the build needs is in one folder outside the repository, by default
`%USERPROFILE%\Benchmix-Android-Tools` (set `BENCHMIX_ANDROID_TOOLS` to move it). Nothing is
installed into Windows and nothing is added to PATH.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\android\setup-tools.ps1 -AcceptAndroidSdkLicence -WithEmulator -WithNdk
powershell -ExecutionPolicy Bypass -File scripts\android\build-apk.ps1 -Version 1.2.0-beta
```

| Script | What it does |
| --- | --- |
| `setup-tools.ps1` | Downloads, checks and unpacks a private .NET SDK with the Android workload, Microsoft's OpenJDK, and the Android SDK. `-AcceptAndroidSdkLicence` is the owner's yes to Google's licence, not the script's. |
| `build-apk.ps1` | Builds one APK for the phone (arm64) and the test phone (x64), always from clean, signs it, verifies the signature, and fails if this machine's user folder is anywhere in it. |
| `make-fixtures.ps1` | Makes the MP3 of a known tone that the self-check measures the phone's decoder with. |
| `build-lame.ps1` | Builds LAME's encoder for both processors with the NDK (run by `build-apk.ps1`; once, then kept). |
| `phone-start.ps1`, `phone-stop.ps1` | The hidden test phone: an Android 16 emulator with no window and no sound. |
| `phone-run.ps1` | Installs an APK on it, starts it, prints its log. `-SelfCheck` runs the app's self-check and exits 0 only on PASS. |
| `phone-check.ps1` | Drives the app through real touches and the real file picker, and compares the exported files with the song and with each other. |
| `release-apk.ps1` | Copies a checked APK to the pick-up folder in OneDrive and to `releases\`. |

**The signing key** is made by `build-apk.ps1` the first time and kept in the tools folder, under
`signing\`, with its password in a file beside it. Neither is in git and neither is printed. Every
build is signed with it, so each installs over the last and the phone's projects are kept. Without
that folder a new build can only be installed after removing the app.

**A compile check without the Android tools** (2026-12-17): `dotnet build
tools/Benchmix.Android.CompileCheck` compiles the app's C# and the files it links against Android's
reference assemblies from NuGet, on any machine with a plain .NET 10 SDK, Linux included. It finds
a compile error before the PC builds; it proves nothing else.

**Always from clean.** A build on top of an earlier one can keep the old table of which C#
methods Android may call. The app then dies at start with *No implementation found for ...
n_onCreate*, and nothing in the build says so (found 2026-12-02).

**The test phone is kept apart from any other emulator on the PC.** Its ports (5600, 5601) are
outside the range adb scans by itself, and it talks to its own adb server on port 5038 with
scanning and network discovery off. Another project's scripts on this PC address "the one
emulator" on adb's defaults and would break if they could see two; `phone-start.ps1` checks from
outside, by which process holds which connection, that they cannot. Never run an adb command
against port 5037 from these scripts.

### On GitHub's machines (2026-12-18)

`.github/workflows/phone.yml` does all of the above with the PC off, on every pull request into
`android` or `main` and every push to `android`: the APK on Linux (`ci-build-apk.sh`, with
`build-lame.sh` and `make-fixtures.ps1`, ffmpeg standing in for Windows' encoder), `dotnet test` on
Windows, and on Linux the hidden phone and the hidden tablet both ways up (`ci-emulator.sh`, the
PC's settings and ports), each running `phone-run.ps1 -SelfCheck` and `phone-check.ps1` under
PowerShell 7 unchanged but for ffmpeg in place of the desktop's command-line tool. Failed checks
and each step's verdict come back as annotations on the commit's check runs
(`ci-annotate.sh`): a cloud session cannot open the run's log, only those.

First green run 2026-12-18 (`6774fab`): 515 + 88 tests with none failed (7 skipped, the ones that
need his songs: `EndToEndTests`, `StemTests`, `StemSplitTests`, which run only on the PC); the
self-check 10 of 10 on phone and tablet; all 36 touch checks on the phone and on the tablet both
ways up. What GitHub's 4-core machines changed:
- **"Play runs in real time" is judged against the device's own sound**: the pace of the output
  that is playing the app's track, read off its count of frames written (`dumpsys
  media.audio_flinger`, the output with an active track). On GitHub's machines that output itself
  runs at 0.91x to 0.97x of real time, and the playhead keeps its pace with no dropouts; against
  the clock alone it read 0.86x to 0.99x and failed about half the runs. On the PC it always
  passed against the clock alone.
  The CI emulator draws at 30 Hz (`hw.lcd.vsync`), not 60.
- **The picker is given time to list a just-pushed song** (`Pick-Song` in `phone-check.ps1`): on a
  device booted a minute before, Downloads did not show it at first. **The Save box is always sent
  to Downloads** (`Save-In-Downloads`): on a fresh tablet it opened on Recent, where Save does nothing,
  with "Downloads" already on screen in the list of places beside it. Save is tapped only once it
  is not greyed, again until the box goes, and a box that stays is closed with Back: one Save tapped
  while Downloads was still loading left the box over the app, and 20 of 36 checks failed behind it.
- **One self-check at a time, app-wide** (`MainActivity.Check.cs`): one tablet run had two exports'
  files go missing mid-check, as if a second self-check had cleared the folder under the first.

It signs with the Benchmix key when the repository's secrets `BENCHMIX_KEYSTORE_B64` (the
keystore, base64) and `BENCHMIX_KEYSTORE_PASS` hold it, and checks the certificate is the key's;
without them a throwaway key signs an APK that is for the hidden devices only. **A beta is
published by the `release` job** when a push to `android` carries a first line in
`scripts/android/release.txt` that ends in `-beta` and has no release yet (the lines after it are
the "new in this version" text), the key is there and every job passed; or by hand, from the
workflow's Run button with a version. A version without `-beta` is never published on its own:
that changes which version he uses day to day, and he is asked first. A release's version code is
`yyMMdd` and 50 plus the UTC hour, above any build the PC makes that day.

## What is proven, and how

**On the PC, `dotnet test`**: `tests/Benchmix.Mobile.Tests` runs the phone's logic against the
desktop's engine. Positions are compared in whole frames with `==`. Gestures are fed as touches
with their times, through `TimelineGestures`, not as calls to the methods behind them.

**On the hidden test phone, the app's self-check** (`phone-run.ps1 -SelfCheck`), and on the real
phone from the ⋮ menu or the first screen. Ten measurements, silent:

| Check | What it measures |
| --- | --- |
| A song comes through unchanged | A WAV whose left channel is its own position is decoded, mixed and written; every sample must be the one that went in, with `==`. |
| A split left alone changes nothing | The same, cut in three places: the file must be the same byte for byte. |
| A splice is crossfaded | A 431 Hz tone with 0.7 s removed and the rest dragged back until it snaps: the largest step at the join against the largest in the steady tone. |
| It saves by itself and reopens | An edit is not on disk before two seconds and is after; the project reopens with it; a version is kept. |
| An MP3 decodes as it should | A known tone as an MP3, through the phone's decoder: its length, where the tone starts, its level and its pitch. |
| An export holds only what is heard | A tone split in three, its last second carried to track 2 with the app's own calls: with track 2 muted the file ends at 3 s plus the tail and is silent after 3 s; with it soloed the file is silent before 3 s. |
| An MP3 export is the mix | 30 s of tone exported as a WAV and as an MP3; the MP3 decoded by the phone's own decoder: how late, how much longer, the level, the pitch, and what is left when the WAV is taken away, lined up. |
| A song opens quickly | That MP3 opened twice: decoded (needs 25 times real time; the first version ran at about 12 on his phone), then from its decoded copy, which must give the same samples, `==`. |
| Sound keeps time and pause holds | With the master at zero: frames played against wall time, dropouts, where Pause lands, and whether ↩ returns to the very frame play started on. |
| An export can be handed to another app | A file put where exports go is read back through the address another app is given, with its name and size as that app is told them. |

**On the hidden test phone, `phone-check.ps1`**: the system file picker, the buttons and the
timeline, through Android's own input. It pulls the exported WAV back to the PC and compares it
with the song, sample for sample; then (milestone 2) the overview, ↩ twice, a clip carried to
track 2, a trim by its handle, M, S, an export with track 2 muted that must end where track 1 does,
the same mix as an MP3 decoded by Windows and measured against that WAV, and a four-minute MP3
opened and opened again; then (milestone 3) Repeat, a loop pulled out by its handle with Loop on,
Copy and Paste onto track 2 at the playhead, Select on a clip on each track, Cut, Paste refused on
track 2 and taken on the top track with the rows kept, and the two carried together by one hold;
then (milestone 4) a word split out, reversed, muffled and put back through the Censor button, and
Undo. The same run goes on the hidden tablet, landscape and portrait.

The numbers are in `docs/VERIFICATION.md`.

## Not proven

- **Nobody has heard anything.** Every claim here is a measurement. The test phone has no sound
  hardware at all.
- **Censoring has never been heard** (built 2026-12-17). Whether a muffled word is beyond
  understanding, and whether reversing or muffling is the better disguise, is for his ears;
  `CensorTests` measures the muffle on tones (3 kHz down more than 50 dB, 100 Hz within 0.5 dB).
- **No real tablet has run it.** The tablet checks are an emulator's screen size and density.
- **Milestone 3 has not been on a phone in a hand** (built 2026-12-17). How Select, Loop and the
  three rows of buttons feel, and whether the blue bar says clearly enough which track Paste goes
  to, are for his test.
- **Milestone 1 was tried by hand on his phone** (2026-12-05: self-check 6 of 6, sound 224 ms
  behind the engine; his step-by-step test went, with three changes asked for and one no-go, the
  OneDrive save). **Milestone 2 has not been on his phone.** Whether his phone's MP3 decoder takes
  many frames a packet is decided on the phone, by the app, each time; his self-check's opening
  line will say how fast it decoded.
- **Sending an export to the OneDrive app** has not been tried: the test phone has no OneDrive.
  What is proven is that the file is served, whole, under its name, to whoever it is sent to.
- **No MP3 from the phone has been heard.** Its measurements are against the WAV of the same mix.
- **The two-finger zoom** is tested as touches on the PC, never on a device: Android's input tool
  has one finger.
- **How the gestures feel**, the hold delay, the snap radius: a proposal until a hand has tried it.
- **A real song's MP3 or M4A.** The decoder is measured on generated sound; his songs opened on
  milestone 1, slowly, and nothing was said to be wrong with them.
- **A long file.** A song is held decoded in memory, about 21 MB a minute. The app refuses a file
  over 20 minutes (`SongProbe.LongestMinutes`); nothing has measured where the phone's real limit is.
- **Bluetooth.** The latency the playhead allows for is read from the AudioTrack; whether it
  includes a headset's own delay is not known.
