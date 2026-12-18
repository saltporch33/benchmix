<#
    Drives Benchmix on the hidden test phone the way a hand would, and checks what happened.

    Everything goes in through Android itself: the song is picked in the system's file picker, the
    buttons are found on screen and tapped, the timeline is touched with real touch events (down,
    held, moved, up), the export is saved through the system's Save box and then pulled back to the
    PC and compared with the song, sample for sample. The app is started with tracing on, and says
    in the log where its timeline is on screen and what is on it; this script reads that.

    It is the phone's counterpart of the desktop's --gesturetest: it proves the controls, through
    the controls. It does not prove sound. The test phone has none.

    Milestone 2 (2026-12-05) adds: the overview, the return button tapped twice, a clip carried
    onto track 2, a trim by a clip's handle, M and S, an export with track 2 muted (it must end
    where track 1 does), an MP3 export decoded on the PC and measured against the WAV of the same
    mix, and how long a four-minute MP3 takes to open, and to open again.

    Milestone 3 (2026-12-17) adds: Repeat, a loop pulled out by its handle with Loop on, Copy and
    Paste onto the other track at the playhead, Select with two clips on two tracks, Cut, Paste
    refused on the lower track and taken on the top one with the rows kept, and the two carried
    together with one hold.

    Milestone 4 (2026-12-17) adds: a word split out and censored through the Censor button, reversed,
    then muffled, then put back, and Undo bringing the muffle back.

    -Rotation 1 turns the screen a quarter turn before the app starts (and back to 0 at the end):
    on the hidden tablet, whose natural way up is landscape, 0 is landscape and 1 is portrait.

    Not driven here, because Android's input tool has one finger: the two-finger zoom. That is
    covered by the gesture tests on the PC and by a hand on the real phone.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\phone-check.ps1 [-Apk <path>] [-ShotDir <dir>] [-Rotation 0|1]
    Exit:   0 = every check passed; 1 = one failed, or the phone or the app could not be driven
#>
param(
    [string]$Apk,
    [string]$ShotDir,
    [ValidateSet(0, 1)][int]$Rotation = 0
)

$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
. (Join-Path $tools 'env.ps1')
$Serial = '127.0.0.1:5601'
$Pkg = 'io.github.saltporch33.benchmix'
if (-not $ShotDir) { $ShotDir = Join-Path $tools 'logs\phone-check' }
New-Item -ItemType Directory -Force $ShotDir | Out-Null
$Inv = [System.Globalization.CultureInfo]::InvariantCulture

function A { & $BmxAdb -s $Serial @args 2>$null }
function Sh([string]$command) { & $BmxAdb -s $Serial shell $command 2>$null }

$script:Results = New-Object System.Collections.Generic.List[object]
function Check([string]$name, [bool]$ok, [string]$detail) {
    $script:Results.Add([pscustomobject]@{ Name = $name; Ok = $ok; Detail = $detail })
    Write-Host ("{0}  {1}: {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail)
}
function Shot([string]$name) {
    Sh 'screencap -p /sdcard/benchmix-shot.png' | Out-Null
    A pull /sdcard/benchmix-shot.png (Join-Path $ShotDir "$name.png") | Out-Null
}

# ---- reading the screen ----
# What is on the phone's screen, as Android describes it. Null when Android could not say: it waits
# for the screen to come to rest, and a playing timeline never does.
function Screen {
    Sh 'rm -f /sdcard/benchmix-ui.xml; uiautomator dump /sdcard/benchmix-ui.xml' | Out-Null
    $text = (A shell cat /sdcard/benchmix-ui.xml) -join ''
    if (-not $text) { return $null }
    try { [xml]$text } catch { $null }
}
# A thing on screen by its words or its description. A ? or * in $text stands for any character or
# characters: this script is kept to plain ASCII (Windows PowerShell reads it as such), and the
# app's menu says "Export" with an ellipsis after it.
function Find($screen, [string]$text) {
    if (-not $screen) { return $null }
    $screen.SelectNodes('//node') | Where-Object { $_.text -like $text -or $_.'content-desc' -like $text } | Select-Object -First 1
}
function Centre($node) {
    $m = [regex]::Match($node.bounds, '\[(\d+),(\d+)\]\[(\d+),(\d+)\]')
    @([int](([int]$m.Groups[1].Value + [int]$m.Groups[3].Value) / 2), [int](([int]$m.Groups[2].Value + [int]$m.Groups[4].Value) / 2))
}
function Tap-Node($node) {
    $at = Centre $node
    Sh "input tap $($at[0]) $($at[1])" | Out-Null
}
# Taps the first of several labels that is on screen (a button's words differ a little between Android versions).
function Tap-Text([string[]]$texts, [int]$tries = 12) {
    for ($i = 0; $i -lt $tries; $i++) {
        $screen = Screen
        foreach ($t in $texts) { $n = Find $screen $t; if ($n) { Tap-Node $n; return $true } }
        Start-Sleep -Milliseconds 600
    }
    return $false
}

# Opens a song in Downloads through Android's own file picker. The picker opens where it was last, or
# on Recent. On a device that has just booted, a file pushed a moment ago can take a while to be
# listed (found on GitHub's machines, 2026-12-18: the first pick on a fresh tablet), so Downloads
# is opened again until it shows the file, for up to about half a minute.
function Pick-Song([string]$name) {
    if (-not (Tap-Text @('Open a song'))) { return $false }
    for ($round = 0; $round -lt 5; $round++) {
        Start-Sleep -Seconds 2
        if (Find (Screen) $name) { return (Tap-Text @($name)) }
        if (Tap-Text @('Show roots') 3) { Start-Sleep -Milliseconds 800 }
        Tap-Text @('Downloads') 3 | Out-Null
        Start-Sleep -Seconds 2
        if (Find (Screen) $name) { return (Tap-Text @($name)) }
    }
    return $false
}
# What the device's sound output has played, in seconds per output, and the device's clock when it
# was read: each output's own count of frames written, from the sound system's dump. An output with
# a track playing is the app's (nothing else plays on the hidden device): that is the sound the
# playhead must keep to. Another output can go on writing silence at its own pace meanwhile.
function Sound-Clock {
    $lines = @(Sh 'date +%s%N; dumpsys media.audio_flinger')
    if ($lines.Count -lt 2 -or "$($lines[0])".Trim() -notmatch '^\d+$') { return $null }
    $played = @{}; $ours = @{}; $thread = $null; $rate = 0
    foreach ($l in $lines) {
        if ($l -match '^\s*Output thread (0x[0-9a-fA-F]+)') { $thread = $Matches[1]; $rate = 0 }
        elseif ($thread -and $l -match '^\s*Sample rate: (\d+) Hz') { $rate = [int]$Matches[1] }
        elseif ($thread -and $rate -gt 0 -and $l -match '^\s*Frames written: (\d+)') { $played[$thread] = [double]$Matches[1] / $rate }
        elseif ($thread -and $l -match '^\s*\d+ Tracks of which ([1-9]\d*) are active') { $ours[$thread] = $true }
    }
    if ($played.Count -eq 0) { return $null }
    [pscustomobject]@{ At = [double]"$($lines[0])".Trim() / 1e9; Played = $played; Ours = $ours }
}
# The Save box opens where a file was last saved, or on Recent, where nothing can be saved (its Save
# button is greyed there). It is always sent to Downloads, and Save is tapped only once it takes a
# tap, again until the box has gone. On a tablet the list of places stays open beside the files, so
# the word "Downloads" on screen does not mean the box is there (found on GitHub's machines,
# 2026-12-18: Save tapped on Recent, and no file; then Save tapped while Downloads was still
# loading, and the box stayed open over the app for every check after it). A box that will not go
# is closed with Back, so one failed save is one failed check. What the box last showed is kept for
# the failure's detail.
$script:SaveBoxSaw = ''
function Save-Button($screen) {
    if (-not $screen) { return $null }
    $screen.SelectNodes('//node') | Where-Object { $_.text -like 'Save' -or $_.'content-desc' -like 'Save' } | Select-Object -First 1
}
function Save-In-Downloads {
    $script:SaveBoxSaw = 'the Save box never opened'
    $screen = $null
    for ($i = 0; $i -lt 20 -and -not (Save-Button $screen); $i++) { Start-Sleep -Milliseconds 600; $screen = Screen }
    if (-not (Save-Button $screen)) { return $false }
    if (Tap-Text @('Show roots') 2) { Start-Sleep -Milliseconds 800 }
    Tap-Text @('Downloads') 5 | Out-Null
    for ($i = 0; $i -lt 15; $i++) {
        Start-Sleep -Milliseconds 800
        $screen = Screen
        if (-not $screen) { continue }
        $save = Save-Button $screen
        if (-not $save) { return $true }
        $script:SaveBoxSaw = 'Save ' + $(if ($save.enabled -eq 'true') { 'usable' } else { 'greyed' }) + '; on screen: ' +
            ((@($screen.SelectNodes('//node') | ForEach-Object { if ($_.text) { $_.text } elseif ($_.'content-desc') { $_.'content-desc' } }) | Select-Object -First 30) -join '|')
        if ($save.enabled -eq 'true') { Tap-Node $save; Start-Sleep -Milliseconds 1200 }
    }
    Sh 'input keyevent KEYCODE_BACK' | Out-Null
    return $false
}
# Asks Android to list a file just pushed, so the picker need not wait for it to notice by itself.
function Announce([string]$path) {
    Sh "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d 'file://$($path -replace ' ', '%20')'" | Out-Null
}

# ---- reading the app's trace ----
function Trace {
    $line = A logcat -d -s 'BenchmixCheck:V' | Select-String ' trace view=' | Select-Object -Last 1
    if (-not $line) { return $null }
    $m = [regex]::Match($line.Line, '^(\d\d-\d\d \d\d:\d\d:\d\d\.\d+).* trace view=(\d+),(\d+),(\d+)x(\d+) overview=0-(\d+) ruler=(\d+)-(\d+) lanes=([\d\-,]*) header=(\d+) ms=([\d:,]*) pps=([\d.]+) scroll=(-?[\d.]+) ovlen=([\d.]+) ovpad=([\d.]+) playhead=([\d.]+) playing=(True|False) dirty=(True|False) undo=(.*?) tracks=\[(.*?)\] clips=\[(.*?)\] active=(\d+) modes=([a-z,\-]*)(?: underruns=(?<under>\d+))? status=(.*)$')
    if (-not $m.Success) { return $null }
    $g = $m.Groups
    $clips = @()
    foreach ($c in ($g[21].Value -split ' ' | Where-Object { $_ })) {
        $cm = [regex]::Match($c, '^(\d+):([\d.]+)-([\d.]+)(\*?)(x?)([rm]?)$')
        if ($cm.Success) {
            $clips += [pscustomobject]@{ Track = [int]$cm.Groups[1].Value; StartText = $cm.Groups[2].Value; EndText = $cm.Groups[3].Value
                Start = [double]::Parse($cm.Groups[2].Value, $Inv); End = [double]::Parse($cm.Groups[3].Value, $Inv)
                Selected = $cm.Groups[4].Value -eq '*'; Crossfaded = $cm.Groups[5].Value -eq 'x'; Censor = $cm.Groups[6].Value }
        }
    }
    $tracks = @()
    foreach ($k in ($g[20].Value -split ' ' | Where-Object { $_ })) {
        $km = [regex]::Match($k, '^(\d+):(M?)(S?)(-?)$')
        if ($km.Success) { $tracks += [pscustomobject]@{ Index = [int]$km.Groups[1].Value; Muted = $km.Groups[2].Value -eq 'M'; Soloed = $km.Groups[3].Value -eq 'S'; Heard = $km.Groups[4].Value -ne '-' } }
    }
    $lanes = @($g[9].Value -split ',' | Where-Object { $_ } | ForEach-Object { $p = $_ -split '-'; [pscustomobject]@{ Top = [int]$p[0]; Bottom = [int]$p[1] } })
    $buttons = @($g[11].Value -split ',' | Where-Object { $_ } | ForEach-Object { $p = $_ -split ':'; [pscustomobject]@{ MuteX = [int]$p[0]; Y = [int]$p[1]; SoloX = [int]$p[2] } })
    [pscustomobject]@{
        At = [datetime]::ParseExact($g[1].Value, 'MM-dd HH:mm:ss.fff', $Inv)
        ViewX = [int]$g[2].Value; ViewY = [int]$g[3].Value; Width = [int]$g[4].Value; Height = [int]$g[5].Value
        OverviewBottom = [int]$g[6].Value; RulerTop = [int]$g[7].Value; RulerBottom = [int]$g[8].Value
        Lanes = $lanes; Header = [int]$g[10].Value; Buttons = $buttons
        LaneTop = $lanes[0].Top; LaneBottom = $lanes[0].Bottom
        Pps = [double]::Parse($g[12].Value, $Inv); Scroll = [double]::Parse($g[13].Value, $Inv)
        OvLen = [double]::Parse($g[14].Value, $Inv); OvPad = [double]::Parse($g[15].Value, $Inv)
        Playhead = [double]::Parse($g[16].Value, $Inv); Playing = $g[17].Value -eq 'True'; Dirty = $g[18].Value -eq 'True'
        Undo = $g[19].Value; Tracks = $tracks; Clips = $clips; Active = [int]$g[22].Value
        Modes = @($g[23].Value -split ',' | Where-Object { $_ -and $_ -ne '-' }); Status = $g[24].Value
        Underruns = $(if ($g['under'].Success) { [int]$g['under'].Value } else { -1 })
    }
}
function Wait-For([scriptblock]$condition, [double]$seconds = 10) {
    $until = (Get-Date).AddSeconds($seconds)
    do {
        $t = Trace
        if ($t -and (& $condition $t)) { return $t }
        Start-Sleep -Milliseconds 400
    } while ((Get-Date) -lt $until)
    return Trace
}
function X($t, [double]$seconds) { [int][Math]::Round($t.ViewX + ($seconds - $t.Scroll) * $t.Pps) }
function SecondsAtX($t, [int]$x) { $t.Scroll + ($x - $t.ViewX) / $t.Pps }
function RulerY($t) { [int]($t.ViewY + ($t.RulerTop + $t.RulerBottom) / 2) }
# The middle of a lane's clips: below its header, where the waveform is.
function LaneY($t, [int]$lane = 0) { [int]($t.ViewY + ($t.Lanes[$lane].Top + $t.Header + $t.Lanes[$lane].Bottom) / 2) }
function OverviewY($t) { [int]($t.ViewY + $t.OverviewBottom / 2) }
function OverviewX($t, [double]$seconds) { [int][Math]::Round($t.ViewX + $t.OvPad + $seconds / $t.OvLen * ($t.Width - 2 * $t.OvPad)) }
function TapButton($t, [int]$lane, [string]$which) {
    $b = $t.Buttons[$lane]
    $bx = if ($which -eq 'M') { $b.MuteX } else { $b.SoloX }
    Sh "input tap $($t.ViewX + $bx) $($t.ViewY + $b.Y)" | Out-Null
}
function OnTrack($t, [int]$track) { @($t.Clips | Where-Object { $_.Track -eq $track }) }
function Describe($t) { ($t.Clips | ForEach-Object { "$(if ($_.Track -gt 0) { "t$($_.Track+1):" })$($_.StartText)-$($_.EndText)$(if ($_.Selected) { '*' })$(if ($_.Crossfaded) { 'x' })$($_.Censor)" }) -join ' ' }

# ---- reading the WAVs back on the PC ----
Add-Type -TypeDefinition @'
using System;
using System.IO;
public static class BenchmixWav
{
    // Interleaved samples as float, from 16- or 24-bit PCM or 32-bit float: the three kinds in play here.
    public static float[] Read(string path, out int rate, out int channels)
    {
        rate = 0; channels = 0;
        byte[] b = File.ReadAllBytes(path);
        int format = 0, bits = 0, at = 12, dataAt = -1, dataBytes = 0;
        while (at + 8 <= b.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(b, at, 4);
            int size = BitConverter.ToInt32(b, at + 4);
            if (id == "fmt ")
            {
                format = BitConverter.ToInt16(b, at + 8); channels = BitConverter.ToInt16(b, at + 10);
                rate = BitConverter.ToInt32(b, at + 12); bits = BitConverter.ToInt16(b, at + 22);
                if (format == unchecked((short)0xFFFE) && size >= 26) format = BitConverter.ToInt16(b, at + 32);
            }
            else if (id == "data") { dataAt = at + 8; dataBytes = Math.Min(size, b.Length - dataAt); break; }
            at += 8 + size + (size & 1);
        }
        if (dataAt < 0 || bits == 0) throw new InvalidDataException("not a WAV this reads: " + path);
        int bytesEach = bits / 8, n = dataBytes / bytesEach;
        var x = new float[n];
        for (int i = 0; i < n; i++)
        {
            int p = dataAt + i * bytesEach;
            if (format == 3) x[i] = BitConverter.ToSingle(b, p);
            else if (bits == 16) x[i] = BitConverter.ToInt16(b, p) / 32768f;
            else if (bits == 24) x[i] = (((sbyte)b[p + 2] << 16) | (b[p + 1] << 8) | b[p]) / 8388608f;
            else throw new InvalidDataException(bits + "-bit PCM");
        }
        return x;
    }

    // The export must be the song with [cutFrom, cutTo) taken out: every sample before the join, and
    // every sample from the end of the crossfade on, exactly the song's; then silence to the end.
    public static string Spliced(string song, string export, long join, long cutTo, long fadeFrames, long tailFrames)
    {
        int rate, ch, rate2, ch2;
        float[] s = Read(song, out rate, out ch), e = Read(export, out rate2, out ch2);
        if (rate != rate2 || ch != ch2) return "the export is " + rate2 + " Hz x" + ch2 + ", the song " + rate + " Hz x" + ch;
        long songFrames = s.Length / ch, frames = e.Length / ch, music = join + (songFrames - cutTo);
        if (frames != music + tailFrames) return "the export is " + frames + " frames; " + (music + tailFrames) + " expected";
        long wrongBefore = 0, wrongAfter = 0, wrongTail = 0; double worstInFade = 0, songsOwn = 0;
        for (long f = 0; f < join; f++) for (int c = 0; c < ch; c++) if (e[f * ch + c] != s[f * ch + c]) wrongBefore++;
        for (long f = join + fadeFrames; f < music; f++) for (int c = 0; c < ch; c++) if (e[f * ch + c] != s[(f - join + cutTo) * ch + c]) wrongAfter++;
        for (long f = music; f < frames; f++) for (int c = 0; c < ch; c++) if (e[f * ch + c] != 0f) wrongTail++;
        for (long f = join; f < join + fadeFrames; f++)
        {
            worstInFade = Math.Max(worstInFade, Math.Abs(e[f * ch] - e[(f - 1) * ch]));
            // What the song itself does over the same stretch, on either side of the cut: a click in the music is not a click at the join.
            songsOwn = Math.Max(songsOwn, Math.Max(Math.Abs(s[f * ch] - s[(f - 1) * ch]), Math.Abs(s[(f - join + cutTo) * ch] - s[(f - join + cutTo - 1) * ch])));
        }
        if (wrongBefore + wrongAfter + wrongTail > 0)
            return wrongBefore + " samples before the join, " + wrongAfter + " after the crossfade and " + wrongTail + " in the tail are not the song's";
        return "OK " + frames + " frames; all " + (join * ch) + " samples before the join and all " + ((music - join - fadeFrames) * ch)
             + " after the crossfade are the song's own, and the " + (tailFrames * ch) + " after that are silence; largest step inside the crossfade "
             + worstInFade.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + ", the song's own over the same stretch "
             + songsOwn.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static long Frames(string path) { int rate, ch; return Read(path, out rate, out ch).Length / Math.Max(1, ch); }

    // An MP3, decoded on the PC, against the WAV export of the same mix: how late it comes, how
    // much longer it is, and what is left when the WAV is taken from it, lined up, in dB below the mix.
    public static string Mp3Against(string wav, string decoded, out bool ok)
    {
        int rate, ch, rate2, ch2;
        float[] a = Read(wav, out rate, out ch), b = Read(decoded, out rate2, out ch2);
        ok = false;
        if (rate != rate2 || ch != ch2 || ch != 2) return "the decoded MP3 is " + rate2 + " Hz x" + ch2 + ", the WAV " + rate + " Hz x" + ch;
        // Lined up on the music, not on silence: a second of it, a tenth of a second after it starts.
        int onset = 0;
        while (onset < a.Length / 2 && Math.Abs(a[onset * 2]) <= 0.05f) onset++;
        int from = onset + rate / 10, len = rate;
        int best = 0; double bestError = double.MaxValue;
        for (int lag = 0; lag <= rate / 10; lag++)
        {
            double e = 0;
            for (int f = from; f < from + len && (f + lag) * 2 < b.Length; f++) { double d = b[(f + lag) * 2] - a[f * 2]; e += d * d; }
            if (e < bestError) { bestError = e; best = lag; }
        }
        long framesA = a.Length / 2, framesB = b.Length / 2;
        double signal = 0, rest = 0;
        for (long f = onset; f < framesA - rate && f + best < framesB; f++)
            for (int c = 0; c < 2; c++) { double s = a[f * 2 + c], d = b[(f + best) * 2 + c] - s; signal += s * s; rest += d * d; }
        double db = 10 * Math.Log10(Math.Max(1e-30, rest) / Math.Max(1e-30, signal));
        double longer = (framesB - framesA) / (double)rate;
        // An MP3 keeps how the music sounds, not every sample of its noise: on this song, with its
        // seeded noise, the difference is about 32 dB down (2026-12-05). A file that is not this mix,
        // or is out of line by even a frame, is within a few dB of it.
        ok = db < -20 && longer > -0.01 && longer < 0.15 + best / (double)rate;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return "decoded on the PC " + (best * 1000.0 / rate).ToString("0.0", inv) + " ms later and " + (longer * 1000).ToString("0", inv)
             + " ms longer than the WAV of the same mix; what differs is " + db.ToString("0.0", inv) + " dB below the mix";
    }
}
'@

# ================================================================== the run

A connect $Serial | Out-Null
if ("$(Sh 'getprop sys.boot_completed')".Trim() -ne '1') { Write-Host 'The test phone is not running: scripts\android\phone-start.ps1 first.'; exit 1 }
if (-not $Apk) {
    $Apk = (Get-ChildItem (Join-Path $env:BENCHMIX_ANDROID_OUT 'publish') -Recurse -Filter '*-Signed.apk' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
}
if (-not $Apk -or -not (Test-Path $Apk)) { Write-Host 'No APK: scripts\android\build-apk.ps1 first.'; exit 1 }

# The song: twelve seconds whose level steps every half second, with clicks and seeded noise, so
# no two stretches of it are alike. Made by the desktop's engine tests' recipe, as a 24-bit WAV.
$work = Join-Path $(if ($env:TEMP) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }) 'benchmix-phone-check'
New-Item -ItemType Directory -Force $work | Out-Null
$song = Join-Path $work 'Check Song.wav'
if (-not (Test-Path $song)) {
    Add-Type -TypeDefinition @'
using System; using System.IO;
public static class BenchmixCheckSong {
    public static void Write(string path) {
        const int rate = 48000; int frames = rate * 12; var rnd = new Random(1);
        using (var w = new BinaryWriter(File.Create(path))) {
            int dataBytes = frames * 6;
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + dataBytes); w.Write(new[] { 'W', 'A', 'V', 'E' });
            w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 6); w.Write((short)6); w.Write((short)24);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(dataBytes);
            for (int f = 0; f < frames; f++) {
                double t = f / (double)rate, level = 0.15 + 0.05 * ((int)(t * 2) % 5);
                double v = level * Math.Sin(2 * Math.PI * 431 * t) + 0.02 * (rnd.NextDouble() * 2 - 1);
                if (f % (rate / 4) < 40) v += 0.4 * (1 - (f % (rate / 4)) / 40.0);
                double r = v * 0.8 + 0.01 * Math.Sin(2 * Math.PI * 97 * t);
                foreach (double s in new[] { v, r }) { int q = (int)Math.Round(Math.Max(-1, Math.Min(0.9999999, s)) * 8388607.0); w.Write((byte)q); w.Write((byte)(q >> 8)); w.Write((byte)(q >> 16)); }
            }
        }
    }
}
'@
    [BenchmixCheckSong]::Write($song)
}
$Rate = 48000

Sh "rm -f '/sdcard/Download/Check Song.wav' '/sdcard/Download/Check Song (edit).wav'" | Out-Null
A push $song '/sdcard/Download/Check Song.wav' | Out-Null
Announce '/sdcard/Download/Check Song.wav'
$installed = (A install -r $Apk | Select-Object -Last 1) -join ''
if ($installed -notmatch 'Success') { Write-Host "install failed: $installed"; exit 1 }
Sh "pm clear $Pkg" | Out-Null                                  # a phone with no projects: the same start every time
$autoRotate = "$(Sh 'settings get system accelerometer_rotation')".Trim()
function Restore-Rotation {
    Sh 'settings put system user_rotation 0' | Out-Null
    if ($autoRotate -match '^\d+$') { Sh "settings put system accelerometer_rotation $autoRotate" | Out-Null }
}
Sh 'settings put system accelerometer_rotation 0' | Out-Null
Sh "settings put system user_rotation $Rotation" | Out-Null
Start-Sleep -Seconds 1
A logcat -c | Out-Null
Sh "am start -W -n $Pkg/.MainActivity --ez trace true" | Out-Null

# ---- 1. pick the song in Android's own file picker ----
$picked = Pick-Song 'Check Song.wav'
$t = Wait-For { param($x) $x.Clips.Count -eq 1 -and $x.Width -gt 0 } 20
$opened = (A logcat -d -s 'BenchmixCheck:V' | Select-String 'opened Check Song.wav' | Select-Object -Last 1)
$ok = $picked -and $t -and $t.Clips.Count -eq 1 -and $t.Clips[0].StartText -eq '0' -and $t.Clips[0].EndText -eq '12' -and "$opened" -match 'at 48000 Hz, 12\.000s, output opened'
Check 'Open a song through the file picker' $ok $(if ($opened) { ($opened.Line -replace '^.*BenchmixCheck: ', '') } else { 'the app never said it had opened the song' })
if (-not $ok) { Shot 'failed-open'; Restore-Rotation; Write-Host 'PHONE CHECK: could not get past opening a song'; exit 1 }
Shot '1-opened'

# ---- 2. the ruler moves the playhead; Split cuts there ----
$x1 = X $t 4.0
Sh "input tap $x1 $(RulerY $t)" | Out-Null
$want1 = SecondsAtX $t $x1
$t = Wait-For { param($x) [Math]::Abs($x.Playhead - $want1) -lt 0.001 } 6
Check 'A tap on the ruler moves the playhead there' ([Math]::Abs($t.Playhead - $want1) -lt 0.001) ("tapped at {0:0.000}s, playhead at {1:0.000}s" -f $want1, $t.Playhead)

Tap-Text @('Split') | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 2 } 6
$cutA = if ($t.Clips.Count -eq 2) { $t.Clips[0].EndText } else { '' }
Check 'Split cuts at the playhead' ($t.Clips.Count -eq 2 -and $t.Clips[0].EndText -eq $t.Clips[1].StartText -and [Math]::Abs($t.Clips[0].End - $t.Playhead) -lt 0.00002 -and -not $t.Clips[1].Crossfaded) ("clips: $(Describe $t); undo: $($t.Undo)")

$x2 = X $t 7.0
Sh "input tap $x2 $(RulerY $t)" | Out-Null
$want2 = SecondsAtX $t $x2
Wait-For { param($x) [Math]::Abs($x.Playhead - $want2) -lt 0.001 } 6 | Out-Null
Tap-Text @('Split') | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 3 } 6
$cutB = if ($t.Clips.Count -eq 3) { $t.Clips[2].StartText } else { '' }

# ---- 3. a tap selects; Delete leaves the gap ----
Sh "input tap $(X $t 5.5) $(LaneY $t)" | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 3 -and $x.Clips[1].Selected } 6
Check 'A tap on a clip selects it' ($t.Clips.Count -eq 3 -and $t.Clips[1].Selected -and -not $t.Clips[0].Selected -and -not $t.Clips[2].Selected) ("clips: $(Describe $t)")

Tap-Text @('Delete') | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 2 } 6
Check 'Delete leaves the gap and moves nothing' ($t.Clips.Count -eq 2 -and $t.Clips[0].EndText -eq $cutA -and $t.Clips[1].StartText -eq $cutB -and $t.Status -match '^Clip deleted') ("clips: $(Describe $t); status: $($t.Status)")
Shot '2-gap'

# ---- 4. a drag along the track scrolls and moves no clip ----
$before = Describe $t
$scrollBefore = $t.Scroll
$y = LaneY $t
Sh "input swipe 800 $y 500 $y 400" | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Scroll - $scrollBefore) -gt 0.5 } 6
Check 'A finger dragged along the track scrolls and moves no clip' ([Math]::Abs($t.Scroll - $scrollBefore) -gt 0.5 -and (Describe $t) -eq $before -and $t.Undo -eq 'delete clip') ("scrolled {0:0.00}s; clips: $(Describe $t); undo still: $($t.Undo)" -f ($t.Scroll - $scrollBefore))
Tap-Text @('Fit') | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Scroll - $scrollBefore) -lt 0.01 } 6

# ---- 5. press and hold, carry, drop: it snaps onto the first clip's end and the join is crossfaded ----
$grab = X $t 9.0
$gap = [double]::Parse($cutB, $Inv) - [double]::Parse($cutA, $Inv)
$drop = X $t (9.0 - $gap + 0.08)                                # its start 80 ms short of the join: a few pixels, inside the pull
$mid = [int](($grab + $drop) / 2)
Sh "input motionevent DOWN $grab $y; sleep 0.9; input motionevent MOVE $mid $y; input motionevent MOVE $drop $y; sleep 0.4; input motionevent UP $drop $y" | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 2 -and $x.Clips[1].StartText -eq $cutA } 8
$snapped = $t.Clips.Count -eq 2 -and $t.Clips[1].StartText -eq $cutA -and $t.Clips[1].Crossfaded -and $t.Clips[1].Selected
Check 'Press and hold carries a clip; dropped near another it snaps to it and the join is crossfaded' $snapped ("clips: $(Describe $t); status: $($t.Status)")
Shot '3-spliced'

# ---- 6. undo and redo ----
Tap-Text @('Undo') | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 2 -and $x.Clips[1].StartText -eq $cutB } 6
$undone = $t.Clips[1].StartText -eq $cutB
Tap-Text @('Redo') | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 2 -and $x.Clips[1].StartText -eq $cutA } 6
Check 'Undo takes the move back and Redo makes it again' ($undone -and $t.Clips[1].StartText -eq $cutA -and $t.Clips[1].Crossfaded) ("after redo: $(Describe $t)")

# ---- 7. it saves by itself ----
$t = Wait-For { param($x) -not $x.Dirty } 8
Check 'The project is saved by itself a moment after the last edit' (-not $t.Dirty) ("unsaved changes: $($t.Dirty)")

# ---- 8. play, pause, back to where play started (no sound: the test phone has none) ----
$startAt = X $t 1.0
Sh "input tap $startAt $(RulerY $t)" | Out-Null
$from = SecondsAtX $t $startAt
Wait-For { param($x) [Math]::Abs($x.Playhead - $from) -lt 0.001 } 6 | Out-Null
# The button is found while the screen is at rest; once the song plays the screen never is, and
# Pause is the same button in the same place.
$playAt = Centre (Find (Screen) 'Play')
Sh "input tap $($playAt[0]) $($playAt[1])" | Out-Null
$a = Wait-For { param($x) $x.Playing -and $x.Playhead -gt $from + 0.3 } 8
# Against the device's own sound as well as its clock. The playhead is drawn where the sound is, so
# it can only keep time with the device's output. On GitHub's 4-core machines the hidden devices ran
# 0.86x to 0.89x of real time while its timeline was drawn in software (2026-12-18; the self-check's
# stopwatch measurement 1.0x on the same device). Read off the output's own count of frames played,
# a slow device shows as a slow sound clock, and a fault in the app as a playhead that leaves it.
$c1 = Sound-Clock
Start-Sleep -Milliseconds 4000
$b = Trace
$c2 = Sound-Clock
$speed = if ($a -and $b -and $b.At -gt $a.At) { ($b.Playhead - $a.Playhead) / ($b.At - $a.At).TotalSeconds } else { 0 }
$sound = 0.0; $which = 'the fastest output'     # 0.0, not 0: with an int first, [Math]::Max rounds 0.91 to 1
if ($c1 -and $c2 -and $c2.At -gt $c1.At) {
    $keys = @($c2.Played.Keys | Where-Object { $c1.Played.ContainsKey($_) })
    $mine = @($keys | Where-Object { $c2.Ours.ContainsKey($_) })
    if ($mine.Count -gt 0) { $keys = $mine; $which = "the app's output" }
    foreach ($k in $keys) { $sound = [Math]::Max($sound, ($c2.Played[$k] - $c1.Played[$k]) / ($c2.At - $c1.At)) }
    $all = @($c2.Played.Keys | Where-Object { $c1.Played.ContainsKey($_) } | ForEach-Object {
        "{0}{1} {2:0.00}x" -f $_, $(if ($c2.Ours.ContainsKey($_)) { ' (playing)' } else { '' }), (($c2.Played[$_] - $c1.Played[$_]) / ($c2.At - $c1.At)) })
    $which += "; outputs: " + ($all -join ', ')
}
$window = if ($a -and $b) { ($b.At - $a.At).TotalSeconds } else { 0 }
$drops = if ($a -and $b -and $a.Underruns -ge 0) { "; the app's output ran dry $($b.Underruns - $a.Underruns) times meanwhile" } else { '' }
if ($sound -gt 0.5) {
    $pace = $speed / $sound
    Check 'Play runs in real time' ($a.Playing -and $b.Playing -and $pace -gt 0.9 -and $pace -lt 1.1) ("the playhead {0:0.00}x real time over {1:0.0}s; the device's sound ({5}) {2:0.00}x real time; so the playhead kept {3:0.00}x the sound's pace{4}" -f $speed, $window, $sound, $pace, $drops, $which)
} else {
    Check 'Play runs in real time' ($a.Playing -and $b.Playing -and $speed -gt 0.9 -and $speed -lt 1.1) ("{0:0.00}x over {1:0.0}s (the device's sound clock could not be read)" -f $speed, $window)
}
Sh "input tap $($playAt[0]) $($playAt[1])" | Out-Null
$p = Wait-For { param($x) -not $x.Playing } 6
Start-Sleep -Milliseconds 1200
$q = Trace
Check 'Pause stops and the playhead stays put' (-not $p.Playing -and -not $q.Playing -and $q.Playhead -eq $p.Playhead -and $p.Playhead -gt $from) ("paused at {0:0.000}s, a second later {1:0.000}s" -f $p.Playhead, $q.Playhead)
Tap-Text @('Back to where play started') | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Playhead - $from) -lt 0.00002 } 6
Check 'The return button goes back to where play started' ([Math]::Abs($t.Playhead - $from) -lt 0.00002) ("play started at {0:0.00000}s, playhead now {1:0.00000}s" -f $from, $t.Playhead)
Tap-Text @('Back to where play started') | Out-Null
$t = Wait-For { param($x) $x.Playhead -eq 0 } 6
Check 'Tapped again, the return button goes to 0:00' ($t.Playhead -eq 0) ("playhead now {0:0.00000}s" -f $t.Playhead)

# ---- 8b. the overview: a touch there moves the playhead to that moment and brings it to the middle ----
Tap-Text @('Zoom in') | Out-Null; Start-Sleep -Milliseconds 300; Tap-Text @('Zoom in') | Out-Null     # zoomed in, so the view has somewhere to go
$t = Wait-For { param($x) $x.Pps -gt 150 } 6
Sh "input tap $(OverviewX $t 9.0) $(OverviewY $t)" | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Playhead - 9.0) -lt 0.05 -and [Math]::Abs(($x.Playhead - $x.Scroll) * $x.Pps - $x.Width / 2) -lt 2 } 6
$px = ($t.Playhead - $t.Scroll) * $t.Pps
Check 'A tap on the overview moves the playhead there and brings it into the middle' ([Math]::Abs($t.Playhead - 9.0) -lt (1.5 * $t.OvLen / ($t.Width - 2 * $t.OvPad)) -and [Math]::Abs($px - $t.Width / 2) -lt 2) ("playhead {0:0.000}s (9.000 tapped), {1:0} px from the left of a {2} px view" -f $t.Playhead, $px, $t.Width)
Tap-Text @('Fit') | Out-Null
$t = Wait-For { param($x) $x.Pps -lt 150 } 6

# ---- 9. killed without warning, it comes back as it was ----
$wanted = Describe $t
$wanted = $wanted -replace '\*', ''
Sh "am force-stop $Pkg" | Out-Null
A logcat -c | Out-Null
Sh "am start -W -n $Pkg/.MainActivity --ez trace true" | Out-Null
$t = Wait-For { param($x) $x.Clips.Count -eq 2 -and $x.Width -gt 0 } 20
Check 'Stopped without warning and started again, the project is as it was left' ($t -and ((Describe $t) -replace '\*', '') -eq $wanted) ("clips: $(if ($t) { Describe $t } else { 'none' })")

# ---- 10. export through the Save box, pull the file back, compare it with the song ----
$exported = $false
if (Tap-Text @('More')) {
    Start-Sleep -Milliseconds 600
    if (Tap-Text @('Export?')) {
        Start-Sleep -Milliseconds 600
        if (Tap-Text @('Export', 'EXPORT')) {
            Start-Sleep -Seconds 2
            Tap-Text @('Save on phone', 'SAVE ON PHONE') | Out-Null
            Start-Sleep -Seconds 2
            $exported = Save-In-Downloads
        }
    }
}
$saved = $null
for ($i = 0; $i -lt 20 -and -not $saved; $i++) {
    Start-Sleep -Milliseconds 700
    $saved = A logcat -d -s 'BenchmixCheck:V' | Select-String 'BenchmixCheck: saved ' | Select-Object -Last 1
}
$pulled = Join-Path $work 'Check Song (edit).wav'
Remove-Item $pulled -ErrorAction SilentlyContinue
if ($saved) { A pull '/sdcard/Download/Check Song (edit).wav' $pulled | Out-Null }
if (-not (Test-Path $pulled)) {
    Shot 'failed-export'
    Check 'Export saves a WAV through the Save box' $false $(if ($exported) { "the Save box closed, but no file came back from the phone; the app said: $(if ($saved) { $saved.Line.Trim() } else { 'nothing' })" } else { "the Save box would not save: $script:SaveBoxSaw" })
} else {
    $join = [long][Math]::Round([double]::Parse($cutA, $Inv) * $Rate)
    $cutTo = [long][Math]::Round([double]::Parse($cutB, $Inv) * $Rate)
    $verdict = [BenchmixWav]::Spliced($song, $pulled, $join, $cutTo, [long](0.005 * $Rate), 2 * $Rate)
    Check 'The exported file, pulled back from the phone, is the song with the cut made' ($verdict.StartsWith('OK')) $verdict
}
Shot '4-after-export'

# ================================================================== milestone 2 (2026-12-05)

$repo = Split-Path (Split-Path $PSScriptRoot)

# Exports what is heard through More > Export..., as the format named, into Downloads through the Save
# box, and pulls it back to the PC under a name without spaces. Null when any step failed.
function Export-To-Phone([string]$formatText, [string]$phoneName, [string]$localName) {
    Sh "rm -f '/sdcard/Download/$phoneName'" | Out-Null
    # The log is not cleared: the app writes its trace only when something in it changes, and the
    # script reads the screen from the newest trace.
    $before = @(A logcat -d -s 'BenchmixCheck:V' | Select-String 'BenchmixCheck: saved ').Count
    if (-not (Tap-Text @('More'))) { return $null }
    Start-Sleep -Milliseconds 600
    if (-not (Tap-Text @('Export?'))) { return $null }
    Start-Sleep -Milliseconds 600
    if (-not (Tap-Text @($formatText))) { return $null }
    if (-not (Tap-Text @('Export', 'EXPORT'))) { return $null }
    if (-not (Tap-Text @('Save on phone', 'SAVE ON PHONE') 40)) { return $null }
    Start-Sleep -Seconds 2
    if (-not (Save-In-Downloads)) { return $null }
    $saved = $false
    for ($i = 0; $i -lt 30 -and -not $saved; $i++) {
        Start-Sleep -Milliseconds 700
        $saved = @(A logcat -d -s 'BenchmixCheck:V' | Select-String 'BenchmixCheck: saved ').Count -gt $before
    }
    if (-not $saved) { return $null }
    $local = Join-Path $work $localName
    Remove-Item $local -ErrorAction SilentlyContinue
    A pull "/sdcard/Download/$phoneName" $local | Out-Null
    Sh "rm -f '/sdcard/Download/$phoneName'" | Out-Null
    if (Test-Path $local) { return $local } else { return $null }
}

# The desktop's own command-line tool, on the desktop's own SDK (not the private one this script's
# tools use): decodes a file as the desktop app does, through Windows.
function Invoke-Cli([string[]]$arguments, [string]$logName) {
    if ($env:OS -ne 'Windows_NT') {
        # GitHub's Linux machines (.github/workflows/phone.yml) have no Windows decoder or encoder:
        # ffmpeg stands in for the two things asked of the tool here. Its decoder drops LAME's padding.
        $log = Join-Path $work $logName
        $ff = @('-nostdin', '-loglevel', 'error', '-y', '-i', $arguments[1], '-fflags', '+bitexact', '-map_metadata', '-1')
        if ($arguments[0] -eq 'decode') { $ff += '-ar', $arguments[4], '-c:a', 'pcm_s16le', $arguments[2] }
        else { $ff += '-t', $arguments[4], '-c:a', 'libmp3lame', '-b:a', '192k', $arguments[2] }
        & ffmpeg @ff 2> $log
        return $LASTEXITCODE
    }
    $keep = @{}
    foreach ($n in 'DOTNET_ROOT', 'DOTNET_MULTILEVEL_LOOKUP') { $keep[$n] = [Environment]::GetEnvironmentVariable($n); [Environment]::SetEnvironmentVariable($n, $null) }
    # Start-Process -Wait waits for every process the build starts, and a compile leaves the
    # compiler server and MSBuild's nodes running for ten minutes after it (found 2026-12-17: the
    # run stood still that long here). No server, no nodes kept: the build ends with dotnet.
    $quiet = @{ 'UseSharedCompilation' = 'false'; 'MSBUILDDISABLENODEREUSE' = '1'; 'DOTNET_CLI_USE_MSBUILD_SERVER' = '0' }
    foreach ($n in $quiet.Keys) { $keep[$n] = [Environment]::GetEnvironmentVariable($n); [Environment]::SetEnvironmentVariable($n, $quiet[$n]) }
    try {
        $log = Join-Path $work $logName
        $all = @('run', '--project', (Join-Path $repo 'tools\Benchmix.Cli\Benchmix.Cli.csproj'), '-c', 'Release', '--') + $arguments
        $p = Start-Process -FilePath 'dotnet' -ArgumentList $all -NoNewWindow -Wait -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        return $p.ExitCode
    }
    finally { foreach ($n in $keep.Keys) { [Environment]::SetEnvironmentVariable($n, $keep[$n]) } }
}

# ---- 11. a clip carried onto track 2, at the same moment ----
Tap-Text @('Fit') | Out-Null
$t = Wait-For { param($x) $x.Lanes.Count -eq 2 } 6
$first = (OnTrack $t 0)[0]
$grab = X $t (($first.Start + $first.End) / 2)
$y0 = LaneY $t 0
$y1 = LaneY $t 1
Sh "input motionevent DOWN $grab $y0; sleep 0.9; input motionevent MOVE $grab $([int](($y0 + $y1) / 2)); input motionevent MOVE $grab $y1; sleep 0.4; input motionevent UP $grab $y1" | Out-Null
$t = Wait-For { param($x) (OnTrack $x 1).Count -eq 1 } 8
$on2 = @(OnTrack $t 1)
$on1 = @(OnTrack $t 0)
Check 'Press and hold carries a clip onto track 2, at the same moment' ($on2.Count -eq 1 -and $on2[0].StartText -eq $first.StartText -and $on2[0].EndText -eq $first.EndText -and $on1.Count -eq 1 -and -not $on1[0].Crossfaded) ("clips: $(Describe $t); status: $($t.Status)")
Shot '5-track-2'

# ---- 12. a trim by the clip's handle (snap off, so the end lands where the finger lets go) ----
Tap-Text @('Snap') | Out-Null
$t = Wait-For { param($x) $true } 2
$c2 = (OnTrack $t 1)[0]
$fromX = (X $t $c2.End) - 4
$toX = X $t ($c2.End - 1.0)
Sh "input swipe $fromX $y1 $toX $y1 800" | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'trim clip end' -and -not $x.Dirty } 8
$c2b = (OnTrack $t 1)[0]
$wantEnd = (SecondsAtX $t $toX) + 4 / $t.Pps
Check "A clip's handle trims that end and nothing else" ($c2b.StartText -eq $c2.StartText -and [Math]::Abs($c2b.End - $wantEnd) -lt (2 / $t.Pps) -and $t.Undo -eq 'trim clip end') ("end {0:0.000}s, let go at {1:0.000}s; clips: $(Describe $t)" -f $c2b.End, $wantEnd)
Tap-Text @('Snap') | Out-Null
Shot '6-trimmed'

# ---- 13. M mutes track 2 ----
$t = Wait-For { param($x) $true } 2
TapButton $t 1 'M'
$t = Wait-For { param($x) $x.Tracks.Count -eq 2 -and $x.Tracks[1].Muted } 6
Check 'M mutes track 2' ($t.Tracks[1].Muted -and -not $t.Tracks[1].Heard -and $t.Tracks[0].Heard -and $t.Undo -eq 'mute Track 2') ("undo: $($t.Undo); status: $($t.Status)")

# ---- 14. an export with track 2 muted ends where track 1 does ----
$wavLocal = Export-To-Phone 'WAV, 32-bit float' 'Check Song (edit).wav' 'muted-export.wav'
$t = Trace
if (-not $wavLocal) {
    Shot 'failed-muted-export'
    Check 'With track 2 muted, the export ends where track 1 does' $false "the export could not be driven, or no file came back; the Save box: $script:SaveBoxSaw"
} else {
    $lastEnd = (OnTrack $t 0)[-1].EndText
    $expected = [long][Math]::Round([double]::Parse($lastEnd, $Inv) * $Rate) + 2 * $Rate
    $got = [BenchmixWav]::Frames($wavLocal)
    Check 'With track 2 muted, the export ends where track 1 does' ($got -eq $expected -and $t.Status -match 'Left out: Track 2 \(muted\)') ("{0} frames, {1} expected (track 1 ends at {2}s, then the two-second tail); status: {3}" -f $got, $expected, $lastEnd, $t.Status)
}

# ---- 15. the same mix as an MP3, decoded on the PC and measured against that WAV ----
$mp3Local = Export-To-Phone 'MP3, 320 kbps' 'Check Song (edit).mp3' 'muted-export.mp3'
if (-not $mp3Local -or -not $wavLocal) {
    Shot 'failed-mp3-export'
    Check 'An MP3 export, decoded on the PC, is the WAV export of the same mix' $false "the MP3 export could not be driven, or no file came back; the Save box: $script:SaveBoxSaw"
} else {
    $decoded = Join-Path $work 'muted-export.mp3.wav'
    Remove-Item $decoded -ErrorAction SilentlyContinue
    $exit = Invoke-Cli @('decode', $mp3Local, $decoded, '--rate', "$Rate") 'cli-decode.log'
    if ($exit -ne 0 -or -not (Test-Path $decoded)) {
        Check 'An MP3 export, decoded on the PC, is the WAV export of the same mix' $false "Windows could not decode it (exit $exit)"
    } else {
        $mp3ok = $false
        $verdict = [BenchmixWav]::Mp3Against($wavLocal, $decoded, [ref]$mp3ok)
        $kbps = (Get-Item $mp3Local).Length * 8 / ([BenchmixWav]::Frames($wavLocal) / $Rate) / 1000
        Check 'An MP3 export, decoded on the PC, is the WAV export of the same mix' $mp3ok ("{0}; about {1:0} kbps" -f $verdict, $kbps)
    }
}

# ---- 16. S on track 1 silences track 2; S again ends the solo ----
$t = Wait-For { param($x) $true } 2
TapButton $t 1 'M'
$t = Wait-For { param($x) -not $x.Tracks[1].Muted } 6
TapButton $t 0 'S'
$t = Wait-For { param($x) $x.Tracks[0].Soloed } 6
$soloed = $t.Tracks[0].Soloed -and $t.Tracks[0].Heard -and -not $t.Tracks[1].Heard
TapButton $t 0 'S'
$t = Wait-For { param($x) -not $x.Tracks[0].Soloed } 6
Check 'S on track 1 silences track 2, and S again ends the solo' ($soloed -and $t.Tracks[0].Heard -and $t.Tracks[1].Heard) ("after the second S: $(($t.Tracks | ForEach-Object { "$($_.Index + 1):$(if ($_.Heard) { 'heard' } else { 'silent' })" }) -join ' ')")

# ================================================================== milestone 3 (2026-12-17)
# Where things stand here: the song's track holds one clip from about 4 s to 9 s; track 2 holds one
# from 0 s to about 3 s (carried down in 11, trimmed in 12). Snap is on, nothing is muted or soloed.

function Near([double]$a, [double]$b, [double]$frames = 1) { [Math]::Abs($a - $b) -le ($frames / $Rate + 0.000006) }

# ---- 17. Repeat: a copy straight after the clip, on its very end, crossfaded ----
Tap-Text @('Fit') | Out-Null
$t = Wait-For { param($x) $x.Lanes.Count -eq 2 } 6
$a2 = (OnTrack $t 1)[0]
Sh "input tap $(X $t (($a2.Start + $a2.End) / 2)) $(LaneY $t 1)" | Out-Null
$t = Wait-For { param($x) (OnTrack $x 1)[0].Selected } 6
Tap-Text @('Repeat') | Out-Null
$t = Wait-For { param($x) (OnTrack $x 1).Count -eq 2 } 6
$r2 = @(OnTrack $t 1)
Check 'Repeat puts a copy straight after the clip, on its very end, crossfaded' ($r2.Count -eq 2 -and $r2[1].StartText -eq $a2.EndText -and $r2[1].Crossfaded -and $r2[1].Selected -and $t.Undo -eq 'repeat clip') ("track 2: $(Describe $t); undo: $($t.Undo)")
$e2 = $a2.End - $a2.Start
Shot '7-repeated'

# ---- 18. Loop on: the loop's end handle pulled out to 2.6 lengths makes three plays, whole ----
Tap-Text @('Loop') | Out-Null
$t = Wait-For { param($x) $x.Modes -contains 'loop' } 6
$fromX = (X $t (2 * $e2 + $a2.Start)) - 4
$toX = X $t ($a2.Start + 2.6 * $e2)
$y1 = LaneY $t 1
Sh "input swipe $fromX $y1 $toX $y1 900" | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'loop clip' -and (OnTrack $x 1).Count -eq 3 } 8
$l2 = @(OnTrack $t 1)
$whole = $l2.Count -eq 3 -and $l2[1].StartText -eq $l2[0].EndText -and $l2[2].StartText -eq $l2[1].EndText -and $l2[1].Crossfaded -and $l2[2].Crossfaded -and (Near ($l2[2].End - $l2[2].Start) $e2 2)
Check 'With Loop on, a clip end pulled out repeats it in whole repeats, butt to butt' ($whole -and $t.Status -match '^Looped 3') ("track 2: $(Describe $t); status: $($t.Status)")
Tap-Text @('Loop') | Out-Null
$t = Wait-For { param($x) -not ($x.Modes -contains 'loop') } 6
Shot '8-looped'

# ---- 19. Copy on the song's track, Paste onto track 2 at the playhead ----
$c1 = (OnTrack $t 0)[0]
Sh "input tap $(X $t (($c1.Start + $c1.End) / 2)) $(LaneY $t 0)" | Out-Null
$t = Wait-For { param($x) (OnTrack $x 0)[0].Selected } 6
Tap-Text @('Copy') | Out-Null
$t = Wait-For { param($x) $x.Modes -contains 'clipboard' } 6
$copied = $t.Status -match '^Copied ' -and $t.Undo -eq 'loop clip'
$beforePaste = Describe $t
Sh "input tap $(X $t 0.5) $(RulerY $t)" | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Playhead - 0.5) -lt 0.05 } 6
$p = $t.Playhead
Sh "input tap $(X $t 0.2) $(LaneY $t 1)" | Out-Null              # track 2: where it goes
$t = Wait-For { param($x) $x.Active -eq 1 } 6
Tap-Text @('Paste') | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'paste clip' } 6
$new = @(OnTrack $t 1 | Where-Object { $_.Selected })
$pasted = $new.Count -eq 1 -and (Near $new[0].Start $p) -and (Near ($new[0].End - $new[0].Start) ($c1.End - $c1.Start)) -and @(OnTrack $t 0).Count -eq 1
Check 'Copy, then Paste on track 2 lands the clip on the playhead, the same length' ($copied -and $pasted -and $t.Status -notmatch 'tempo|section') ("playhead {0:0.00000}s; track 2: $(Describe $t); status: $($t.Status)" -f $p)
Tap-Text @('Undo') | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'loop clip' } 6
Check 'Undo takes the paste back' ((Describe $t) -replace '\*', '' -eq ($beforePaste -replace '\*', '')) ("clips: $(Describe $t)")

# ---- 20. Select: a clip on each track; Cut takes both; Paste refused on track 2, taken on the top ----
Tap-Text @('Select several') | Out-Null
$t = Wait-For { param($x) $x.Modes -contains 'select' } 6
$c1 = (OnTrack $t 0)[0]
$f2 = (OnTrack $t 1)[0]
Sh "input tap $(X $t (($c1.Start + $c1.End) / 2)) $(LaneY $t 0)" | Out-Null
Start-Sleep -Milliseconds 500
Sh "input tap $(X $t (($f2.Start + $f2.End) / 2)) $(LaneY $t 1)" | Out-Null
$t = Wait-For { param($x) @($x.Clips | Where-Object { $_.Selected }).Count -eq 2 } 6
$two = @($t.Clips | Where-Object { $_.Selected }).Count -eq 2 -and (OnTrack $t 0)[0].Selected -and (OnTrack $t 1)[0].Selected
Check 'With Select on, a tap on a clip on each track selects both' ($two -and $t.Status -eq '2 clips selected.') ("clips: $(Describe $t); status: $($t.Status)")
Tap-Text @('Cut') | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'cut 2 clips' } 6
Check 'Cut takes both and leaves the gaps' (@(OnTrack $t 0).Count -eq 0 -and @(OnTrack $t 1).Count -eq 2 -and (OnTrack $t 1)[0].StartText -eq $f2.EndText -and $t.Status -match '^Cut 2 clips on both tracks') ("clips: $(Describe $t); status: $($t.Status)")
Tap-Text @('Paste') | Out-Null                                    # track 2 was touched last
$t = Wait-For { param($x) $x.Status -match '^Those clips came off both tracks' } 6
Check 'Clips off both tracks are refused on track 2, with the reason' ($t.Status -match 'so they paste onto ' -and $t.Undo -eq 'cut 2 clips') ("status: $($t.Status)")
Sh "input tap $(X $t 1.0) $(LaneY $t 0)" | Out-Null              # the song's track, empty now
$t = Wait-For { param($x) $x.Active -eq 0 } 6
Sh "input tap $(X $t 1.0) $(RulerY $t)" | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Playhead - 1.0) -lt 0.05 } 6
$p = $t.Playhead
Tap-Text @('Paste') | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'paste 2 clips' } 6
$top = @(OnTrack $t 0 | Where-Object { $_.Selected })
$low = @(OnTrack $t 1 | Where-Object { $_.Selected })
$rows = $top.Count -eq 1 -and $low.Count -eq 1 -and (Near $low[0].Start $p) -and (Near ($top[0].Start - $low[0].Start) ($c1.Start - $f2.Start) 2)
Check 'On the top track the two paste with their rows and their distance kept' $rows ("playhead {0:0.00000}s; clips: $(Describe $t)" -f $p)
Shot '9-pasted-two'

# ---- 21. one hold carries both selected clips, by the same amount (Snap off, so it lands where let go) ----
Tap-Text @('Snap') | Out-Null
$t = Wait-For { param($x) -not ($x.Modes -contains 'snap') } 6
$top0 = @(OnTrack $t 0 | Where-Object { $_.Selected })[0]
$low0 = @(OnTrack $t 1 | Where-Object { $_.Selected })[0]
$grab = X $t (($low0.Start + [Math]::Min($low0.End, $low0.Start + 1.0)) / 2)
$drop = $grab + [int](0.8 * $t.Pps)
$y1 = LaneY $t 1
Sh "input motionevent DOWN $grab $y1; sleep 0.9; input motionevent MOVE $([int](($grab + $drop) / 2)) $y1; input motionevent MOVE $drop $y1; sleep 0.4; input motionevent UP $drop $y1" | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'move 2 clips' -and -not $x.Dirty } 8
$top1 = @(OnTrack $t 0 | Where-Object { $_.Selected })
$low1 = @(OnTrack $t 1 | Where-Object { $_.Selected })
$together = $top1.Count -eq 1 -and $low1.Count -eq 1 -and ($low1[0].Start - $low0.Start) -gt 0.5 -and (Near ($top1[0].Start - $top0.Start) ($low1[0].Start - $low0.Start) 1)
Check 'One hold carries both selected clips, each by the same amount' ($together -and $t.Status -match '^2 clips moved') ("moved {0:0.00000}s and {1:0.00000}s; status: $($t.Status)" -f $(if ($top1) { $top1[0].Start - $top0.Start } else { 0 }), $(if ($low1) { $low1[0].Start - $low0.Start } else { 0 }))
Tap-Text @('Snap') | Out-Null
Tap-Text @('Select several') | Out-Null
$t = Wait-For { param($x) ($x.Modes -contains 'snap') -and -not ($x.Modes -contains 'select') } 6
Shot '10-carried-two'

# ---- 22. Censor: a word split out of the song's track, reversed, muffled, put back; Undo ----
Tap-Text @('Fit') | Out-Null
$t = Wait-For { param($x) $x.Lanes.Count -eq 2 } 6
$w = @(OnTrack $t 0 | Sort-Object { $_.End - $_.Start } -Descending)[0]
$len = $w.End - $w.Start
Sh "input tap $(X $t ($w.Start + 0.1 * $len)) $(LaneY $t 0)" | Out-Null      # the song's track is the one cut
$t = Wait-For { param($x) $x.Active -eq 0 } 6
foreach ($at in @(0.4, 0.6)) {
    $want = $w.Start + $at * $len
    Sh "input tap $(X $t $want) $(RulerY $t)" | Out-Null
    $t = Wait-For { param($x) [Math]::Abs($x.Playhead - $want) -lt 0.05 } 6
    Tap-Text @('Split') | Out-Null
    $n = @(OnTrack $t 0).Count
    $t = Wait-For { param($x) @(OnTrack $x 0).Count -eq $n + 1 } 6
}
$word = @(OnTrack $t 0 | Where-Object { $_.Start -gt $w.Start + 0.3 * $len -and $_.End -lt $w.Start + 0.7 * $len })
$beforeCensor = Describe $t
if ($word.Count -eq 1) {
    $word = $word[0]
    Sh "input tap $(X $t (($word.Start + $word.End) / 2)) $(LaneY $t 0)" | Out-Null
    $t = Wait-For { param($x) @(OnTrack $x 0 | Where-Object { $_.Selected -and $_.StartText -eq $word.StartText }).Count -eq 1 } 6
}
function Censored($x, [string]$how) { @(OnTrack $x 0 | Where-Object { $_.StartText -eq $word.StartText -and $_.EndText -eq $word.EndText -and $_.Censor -eq $how }).Count -eq 1 }
$steps = @(
    @{ Item = 'Reverse*'; Undo = 'reverse clip'; How = 'r'; Says = '^Reversed the clip'; Name = 'Censor > Reverse reverses the word in place, and nothing else changes' },
    @{ Item = 'Muffle*'; Undo = 'muffle clip'; How = 'm'; Says = '^Muffled the clip'; Name = 'Censor > Muffle muffles the reversed word instead, in place' },
    @{ Item = 'Put the words back'; Undo = 'uncensor clip'; How = ''; Says = '^Put the words back in the clip'; Name = 'Censor > Put the words back plays the song there again' }
)
foreach ($step in $steps) {
    $offered = (Tap-Text @('Censor')) -and (Tap-Text @($step.Item))
    $t = Wait-For { param($x) $x.Undo -eq $step.Undo } 10
    $same = $t -and (((Describe $t) -replace '[*xrm]', '') -eq ($beforeCensor -replace '[*xrm]', ''))      # where every clip is; the joins' X may come and go
    Check $step.Name ($offered -and $same -and (Censored $t $step.How) -and $t.Status -match $step.Says) ("clips: $(if ($t) { Describe $t }); status: $(if ($t) { $t.Status })")
    if ($step.How -eq 'r') { Shot '11-censored' }
}
Tap-Text @('Undo') | Out-Null
$t = Wait-For { param($x) $x.Undo -eq 'muffle clip' } 6
Check 'Undo after putting the words back brings the muffle back' ($t -and (Censored $t 'm')) ("clips: $(if ($t) { Describe $t })")

# ---- 23. a four-minute MP3 opens, and opens again from the project list ----
$long = Join-Path $work 'long-song.mp3'
if (-not (Test-Path $long)) {
    Add-Type -TypeDefinition @'
using System; using System.IO;
public static class BenchmixLongSong {
    public static void Write(string path, int seconds) {
        const int rate = 44100; int frames = rate * seconds; var rnd = new Random(7);
        using (var w = new BinaryWriter(File.Create(path))) {
            int dataBytes = frames * 4;
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + dataBytes); w.Write(new[] { 'W', 'A', 'V', 'E' });
            w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(dataBytes);
            for (int f = 0; f < frames; f++) {
                double t = f / (double)rate, hz = 110 * Math.Pow(2, ((int)(t * 2) % 24) / 12.0);
                double v = 0.25 * Math.Sin(2 * Math.PI * hz * t) + 0.05 * (rnd.NextDouble() * 2 - 1);
                short q = (short)Math.Round(v * 32767);
                w.Write(q); w.Write((short)(q * 0.8));
            }
        }
    }
}
'@
    $longWav = Join-Path $work 'long-song.wav'
    [BenchmixLongSong]::Write($longWav, 240)
    $exit = Invoke-Cli @('excerpt', $longWav, $long, '--seconds', '240', '--mp3') 'cli-long.log'
    Remove-Item $longWav -ErrorAction SilentlyContinue
}
if (-not (Test-Path $long)) {
    Check 'A four-minute MP3 opens, and opens again from the project list' $false 'the PC could not make the four-minute MP3'
} else {
    Sh "rm -f '/sdcard/Download/Long Song.mp3'" | Out-Null
    A push $long '/sdcard/Download/Long Song.mp3' | Out-Null
    Announce '/sdcard/Download/Long Song.mp3'
    Sh 'input keyevent KEYCODE_BACK' | Out-Null                 # back to the project list
    Start-Sleep -Seconds 1
    A logcat -c | Out-Null
    $first = $null; $again = $null
    if (Pick-Song 'Long Song.mp3') {
        for ($i = 0; $i -lt 120 -and -not $first; $i++) {
            Start-Sleep -Milliseconds 500
            $first = A logcat -d -s 'BenchmixCheck:V' | Select-String 'opened Long Song.mp3 .* in ([\d.]+)s' | Select-Object -Last 1
        }
    }
    if ($first) {
        Start-Sleep -Seconds 1
        Sh 'input keyevent KEYCODE_BACK' | Out-Null
        Start-Sleep -Seconds 1
        if (Tap-Text @('Long Song*')) {
            for ($i = 0; $i -lt 60 -and -not $again; $i++) {
                Start-Sleep -Milliseconds 500
                $again = A logcat -d -s 'BenchmixCheck:V' | Select-String 'reopened Long Song.* in ([\d.]+)s' | Select-Object -Last 1
            }
        }
    }
    $s1 = if ($first) { [double]::Parse($first.Matches[0].Groups[1].Value, $Inv) } else { -1 }
    $s2 = if ($again) { [double]::Parse($again.Matches[0].Groups[1].Value, $Inv) } else { -1 }
    Check 'A four-minute MP3 opens, and opens again from the project list' ($s1 -gt 0 -and $s2 -gt 0 -and $s1 -lt 20 -and $s2 -lt 3) ("first opening {0:0.00}s, the next {1:0.00}s (before the fix: about twenty seconds both times on his phone)" -f $s1, $s2)
    Sh "rm -f '/sdcard/Download/Long Song.mp3'" | Out-Null
}

Sh "rm -f '/sdcard/Download/Check Song.wav' '/sdcard/Download/Check Song (edit).wav' '/sdcard/Download/Check Song (edit).mp3' /sdcard/benchmix-ui.xml /sdcard/benchmix-shot.png" | Out-Null

Restore-Rotation
$crash = A logcat -d -s 'AndroidRuntime:E' | Select-String -SimpleMatch 'FATAL EXCEPTION'
if ($crash) { Check 'The app never crashed' $false 'a crash is in the log' }

Write-Host ''
$failed = @($script:Results | Where-Object { -not $_.Ok }).Count
if ($failed -gt 0) { Write-Host "PHONE CHECK: $failed of $($script:Results.Count) failed. Screens: $ShotDir"; exit 1 }
$device = "$(Sh 'wm size')".Trim() -replace '^Physical size:\s*', ''
Write-Host "PHONE CHECK: all $($script:Results.Count) passed on the hidden test device ($device, rotation $Rotation), through real touches. Screens: $ShotDir"
exit 0
