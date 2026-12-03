<#
    Drives Benchmix on the hidden test phone the way a hand would, and checks what happened.

    Everything goes in through Android itself: the song is picked in the system's file picker, the
    buttons are found on screen and tapped, the timeline is touched with real touch events (down,
    held, moved, up), the export is saved through the system's Save box and then pulled back to the
    PC and compared with the song, sample for sample. The app is started with tracing on, and says
    in the log where its timeline is on screen and what is on it; this script reads that.

    It is the phone's counterpart of the desktop's --gesturetest: it proves the controls, through
    the controls. It does not prove sound. The test phone has none.

    Not driven here, because Android's input tool has one finger: the two-finger zoom. That is
    covered by the gesture tests on the PC and by a hand on the real phone.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\phone-check.ps1 [-Apk <path>] [-ShotDir <dir>]
    Exit:   0 = every check passed; 1 = one failed, or the phone or the app could not be driven
#>
param(
    [string]$Apk,
    [string]$ShotDir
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

# ---- reading the app's trace ----
function Trace {
    $line = A logcat -d -s 'BenchmixCheck:V' | Select-String ' trace view=' | Select-Object -Last 1
    if (-not $line) { return $null }
    $m = [regex]::Match($line.Line, '^(\d\d-\d\d \d\d:\d\d:\d\d\.\d+).* trace view=(\d+),(\d+),(\d+)x(\d+) ruler=0-(\d+) lanes=([\d\-,]*) pps=([\d.]+) scroll=(-?[\d.]+) playhead=([\d.]+) playing=(True|False) dirty=(True|False) undo=(.*?) clips=\[(.*?)\] status=(.*)$')
    if (-not $m.Success) { return $null }
    $clips = @()
    foreach ($c in ($m.Groups[14].Value -split ' ' | Where-Object { $_ })) {
        $cm = [regex]::Match($c, '^(\d+):([\d.]+)-([\d.]+)(\*?)(x?)$')
        if ($cm.Success) {
            $clips += [pscustomobject]@{ Track = [int]$cm.Groups[1].Value; StartText = $cm.Groups[2].Value; EndText = $cm.Groups[3].Value
                Start = [double]::Parse($cm.Groups[2].Value, $Inv); End = [double]::Parse($cm.Groups[3].Value, $Inv)
                Selected = $cm.Groups[4].Value -eq '*'; Crossfaded = $cm.Groups[5].Value -eq 'x' }
        }
    }
    $lane = ($m.Groups[7].Value -split ',')[0] -split '-'
    [pscustomobject]@{
        At = [datetime]::ParseExact($m.Groups[1].Value, 'MM-dd HH:mm:ss.fff', $Inv)
        ViewX = [int]$m.Groups[2].Value; ViewY = [int]$m.Groups[3].Value; Width = [int]$m.Groups[4].Value; Height = [int]$m.Groups[5].Value
        Ruler = [int]$m.Groups[6].Value; LaneTop = [int]$lane[0]; LaneBottom = [int]$lane[1]
        Pps = [double]::Parse($m.Groups[8].Value, $Inv); Scroll = [double]::Parse($m.Groups[9].Value, $Inv)
        Playhead = [double]::Parse($m.Groups[10].Value, $Inv); Playing = $m.Groups[11].Value -eq 'True'; Dirty = $m.Groups[12].Value -eq 'True'
        Undo = $m.Groups[13].Value; Clips = $clips; Status = $m.Groups[15].Value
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
function RulerY($t) { [int]($t.ViewY + $t.Ruler / 2) }
function LaneY($t) { [int]($t.ViewY + ($t.LaneTop + $t.LaneBottom) / 2) }
function Describe($t) { ($t.Clips | ForEach-Object { "$($_.StartText)-$($_.EndText)$(if ($_.Selected) { '*' })$(if ($_.Crossfaded) { 'x' })" }) -join ' ' }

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
$work = Join-Path $env:TEMP 'benchmix-phone-check'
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
$installed = (A install -r $Apk | Select-Object -Last 1) -join ''
if ($installed -notmatch 'Success') { Write-Host "install failed: $installed"; exit 1 }
Sh "pm clear $Pkg" | Out-Null                                  # a phone with no projects: the same start every time
A logcat -c | Out-Null
Sh "am start -W -n $Pkg/.MainActivity --ez trace true" | Out-Null

# ---- 1. pick the song in Android's own file picker ----
$picked = $false
if (Tap-Text @('Open a song')) {
    Start-Sleep -Seconds 2
    if (-not (Find (Screen) 'Check Song.wav')) {
        if (Tap-Text @('Show roots')) { Start-Sleep -Milliseconds 800; Tap-Text @('Downloads') | Out-Null; Start-Sleep -Seconds 1 }
    }
    $picked = Tap-Text @('Check Song.wav')
}
$t = Wait-For { param($x) $x.Clips.Count -eq 1 -and $x.Width -gt 0 } 20
$opened = (A logcat -d -s 'BenchmixCheck:V' | Select-String 'opened Check Song.wav' | Select-Object -Last 1)
$ok = $picked -and $t -and $t.Clips.Count -eq 1 -and $t.Clips[0].StartText -eq '0' -and $t.Clips[0].EndText -eq '12' -and "$opened" -match 'at 48000 Hz, 12\.000s, output opened'
Check 'Open a song through the file picker' $ok $(if ($opened) { ($opened.Line -replace '^.*BenchmixCheck: ', '') } else { 'the app never said it had opened the song' })
if (-not $ok) { Shot 'failed-open'; Write-Host 'PHONE CHECK: could not get past opening a song'; exit 1 }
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
Start-Sleep -Milliseconds 1600
$b = Trace
$speed = if ($a -and $b -and $b.At -gt $a.At) { ($b.Playhead - $a.Playhead) / ($b.At - $a.At).TotalSeconds } else { 0 }
Check 'Play runs in real time' ($a.Playing -and $b.Playing -and $speed -gt 0.9 -and $speed -lt 1.1) ("{0:0.00}x over {1:0.0}s" -f $speed, $(if ($a -and $b) { ($b.At - $a.At).TotalSeconds } else { 0 }))
Sh "input tap $($playAt[0]) $($playAt[1])" | Out-Null
$p = Wait-For { param($x) -not $x.Playing } 6
Start-Sleep -Milliseconds 1200
$q = Trace
Check 'Pause stops and the playhead stays put' (-not $p.Playing -and -not $q.Playing -and $q.Playhead -eq $p.Playhead -and $p.Playhead -gt $from) ("paused at {0:0.000}s, a second later {1:0.000}s" -f $p.Playhead, $q.Playhead)
Tap-Text @('Back to where play started') | Out-Null
$t = Wait-For { param($x) [Math]::Abs($x.Playhead - $from) -lt 0.00002 } 6
Check 'The return button goes back to where play started' ([Math]::Abs($t.Playhead - $from) -lt 0.00002) ("play started at {0:0.00000}s, playhead now {1:0.00000}s" -f $from, $t.Playhead)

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
            Start-Sleep -Seconds 3
            # The Save box opens where a file was last saved, or nowhere; make it Downloads.
            $screen = Screen
            if (-not ((Find $screen 'Files in Downloads') -or (Find $screen 'Downloads'))) {
                if (Tap-Text @('Show roots')) { Start-Sleep -Milliseconds 800; Tap-Text @('Downloads') | Out-Null; Start-Sleep -Seconds 1 }
            }
            $exported = Tap-Text @('SAVE', 'Save')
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
    Check 'Export saves a WAV through the Save box' $false $(if ($exported) { 'Save was tapped, but no file came back from the phone' } else { 'the Save box could not be driven' })
} else {
    $join = [long][Math]::Round([double]::Parse($cutA, $Inv) * $Rate)
    $cutTo = [long][Math]::Round([double]::Parse($cutB, $Inv) * $Rate)
    $verdict = [BenchmixWav]::Spliced($song, $pulled, $join, $cutTo, [long](0.005 * $Rate), 2 * $Rate)
    Check 'The exported file, pulled back from the phone, is the song with the cut made' ($verdict.StartsWith('OK')) $verdict
}
Shot '4-after-export'

Sh "rm -f '/sdcard/Download/Check Song.wav' '/sdcard/Download/Check Song (edit).wav' /sdcard/benchmix-ui.xml /sdcard/benchmix-shot.png" | Out-Null

$crash = A logcat -d -s 'AndroidRuntime:E' | Select-String -SimpleMatch 'FATAL EXCEPTION'
if ($crash) { Check 'The app never crashed' $false 'a crash is in the log' }

Write-Host ''
$failed = @($script:Results | Where-Object { -not $_.Ok }).Count
if ($failed -gt 0) { Write-Host "PHONE CHECK: $failed of $($script:Results.Count) failed. Screens: $ShotDir"; exit 1 }
Write-Host "PHONE CHECK: all $($script:Results.Count) passed on the hidden test phone, through real touches. Screens: $ShotDir"
exit 0
