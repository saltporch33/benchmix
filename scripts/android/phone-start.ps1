<#
    Starts Benchmix's test phone (an Android 16 emulator, "bmx36") with NO window and NO sound, and
    waits until Android has booted.

    It is kept apart from any other project's emulator on this PC:
      - its ports (console 5600, adb 5601) are outside the range adb scans by itself (5554-5585),
        so an adb server on the default port never finds it;
      - it talks to its own adb server, on port 5038 with scanning off (env.ps1), which never
        looks at an emulator on the default ports.
    Both halves are checked here from the outside, by which process holds which connection. If
    either fails, the phone is stopped again and the script says so: another project's scripts
    address "the one emulator" and would break if they could see two.

    -Tablet starts the hidden test TABLET instead ("bmx36tab": 2560 x 1600 at 320 dpi, landscape its
    natural way up), on the same ports, so only one of the two runs at a time. It is made the first
    time from the phone's own system image. It is Benchmix's own: never another project's tablet.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\phone-start.ps1 [-Tablet]
    Exit:   0 = booted and apart (or already running); 1 = did not boot; 2 = could not be kept apart
#>
param([int]$TimeoutSeconds = 480, [switch]$Tablet)

$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
. (Join-Path $tools 'env.ps1')
$ConsolePort = 5600
$AdbPort = 5601
$Serial = "127.0.0.1:$AdbPort"
$log = Join-Path $tools $(if ($Tablet) { 'logs\tablet.log' } else { 'logs\phone.log' })
$Avd = if ($Tablet) { 'bmx36tab' } else { 'bmx36' }

# The tablet is made once, beside the phone, from the same system image.
if ($Tablet -and -not (Test-Path (Join-Path $env:ANDROID_AVD_HOME 'bmx36tab.ini'))) {
    $phoneConfig = Join-Path $env:ANDROID_AVD_HOME 'bmx36.avd\config.ini'
    if (-not (Test-Path $phoneConfig)) { 'No test phone to take the system image from: scripts\android\setup-tools.ps1 -WithEmulator first.'; exit 1 }
    $sysdir = ((Get-Content $phoneConfig | Where-Object { $_ -match '^image\.sysdir\.1\s*=' }) -split '=', 2)[1].Trim().TrimEnd('\', '/')
    $image = ($sysdir -replace '[\\/]', ';')
    $avdmanager = Join-Path $env:ANDROID_HOME 'cmdline-tools\latest\bin\avdmanager.bat'
    & cmd.exe /c "echo no| `"$avdmanager`" create avd -n bmx36tab -k `"$image`" --force" 2>&1 | Out-File (Join-Path $tools 'logs\avdmanager.log') -Encoding ascii
    $config = Join-Path $env:ANDROID_AVD_HOME 'bmx36tab.avd\config.ini'
    if (-not (Test-Path $config)) { "avdmanager did not make the test tablet from $image."; exit 1 }
    $lines = Get-Content $config | Where-Object { $_ -notmatch '^(hw\.lcd\.(width|height|density)|hw\.ramSize|hw\.audioInput|hw\.audioOutput|hw\.keyboard|disk\.dataPartition\.size|showDeviceFrame|hw\.initialOrientation)\s*=' }
    $lines += 'hw.lcd.width = 2560', 'hw.lcd.height = 1600', 'hw.lcd.density = 320', 'hw.initialOrientation = landscape', 'hw.ramSize = 3072',
              'hw.audioInput = no', 'hw.audioOutput = no', 'hw.keyboard = yes', 'disk.dataPartition.size = 4G', 'showDeviceFrame = no'
    Set-Content -Path $config -Value $lines -Encoding ascii
}

function Listener([int]$port) {
    (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess
}
# Which of the two is running on our console port, read off the emulator's own command line ("adb emu"
# only finds an emulator by an emulator-NNNN serial, so it cannot say for 127.0.0.1:5601).
function RunningAvd {
    $owner = Listener $ConsolePort
    if (-not $owner) { return $null }
    $command = "$((Get-CimInstance Win32_Process -Filter "ProcessId=$owner" -ErrorAction SilentlyContinue).CommandLine)"
    $m = [regex]::Match($command, '-avd\s+"?(bmx36(tab)?)\b')
    if ($m.Success) { return $m.Groups[1].Value } else { return '?' }
}
function StopOurs {
    # The emulator on our console port, and our adb server, the way phone-stop.ps1 does it: never anything else.
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'phone-stop.ps1') | Out-Null
}
function Apart {
    # Our adb server must hold no connection to an emulator on the default ports, and the default
    # adb server (someone else's, if there is one) must hold none to ours.
    $mine = Listener 5038
    $theirs = Listener 5037
    $bad = @()
    if ($mine) {
        $bad += Get-NetTCPConnection -OwningProcess $mine -State Established -ErrorAction SilentlyContinue |
                Where-Object { $_.RemotePort -ge 5554 -and $_.RemotePort -le 5585 }
    }
    if ($theirs) {
        $bad += Get-NetTCPConnection -OwningProcess $theirs -State Established -ErrorAction SilentlyContinue |
                Where-Object { $_.RemotePort -eq $AdbPort -or $_.RemotePort -eq $ConsolePort }
    }
    return @($bad).Count -eq 0
}

& $BmxAdb start-server 2>$null | Out-Null
if (-not (Apart)) {
    & $BmxAdb kill-server 2>$null | Out-Null
    'NOT APART: this adb server reached an emulator on the default ports. It has been stopped; nothing else was touched.'
    exit 2
}

& $BmxAdb connect $Serial 2>$null | Out-Null
if ("$(& $BmxAdb -s $Serial shell getprop sys.boot_completed 2>$null)".Trim() -eq '1') {
    $running = RunningAvd
    if ($running -ne $Avd) { "$(if ($running -eq 'bmx36tab') { 'The test tablet' } elseif ($running -eq 'bmx36') { 'The test phone' } else { 'Something else' }) is running on these ports: phone-stop.ps1 first."; exit 1 }
    "already running ($Serial, $Avd)"; exit 0
}

if (Listener $ConsolePort) { "Port $ConsolePort is in use by something else. Nothing was started."; exit 1 }

# A stopped emulator leaves a helper behind for up to 20 s ("emulator -kill <pid> -sleep 20") that still
# holds the log it wrote to; the new one cannot write there until it has gone.
for ($i = 0; $i -lt 40; $i++) {
    try { [System.IO.File]::Open($log, 'OpenOrCreate', 'Write', 'None').Dispose(); break } catch { Start-Sleep -Seconds 1 }
}

# -no-window: nothing on screen. -no-audio: nothing from the speakers. -no-snapshot: a clean phone each time.
$emuArgs = @('-avd', $Avd, '-ports', "$ConsolePort,$AdbPort", '-no-window', '-no-audio', '-no-boot-anim', '-no-snapshot',
             '-gpu', 'swiftshader_indirect', '-no-metrics')
Start-Process -FilePath "$env:ANDROID_HOME\emulator\emulator.exe" -ArgumentList $emuArgs -WindowStyle Hidden `
              -RedirectStandardOutput $log -RedirectStandardError "$log.err" | Out-Null

$waited = 0
while ($waited -lt $TimeoutSeconds) {
    Start-Sleep -Seconds 5; $waited += 5
    & $BmxAdb connect $Serial 2>$null | Out-Null
    if ("$(& $BmxAdb -s $Serial shell getprop sys.boot_completed 2>$null)".Trim() -eq '1') {
        if (-not (Apart)) {
            StopOurs
            'NOT APART: the two emulators could see each other. This one has been stopped; nothing else was touched.'
            exit 2
        }
        "booted after $waited s ($Serial, $Avd), apart from any other emulator"
        exit 0
    }
}
'did not boot in time:'
Get-Content $log -Tail 12 -ErrorAction SilentlyContinue
Get-Content "$log.err" -Tail 12 -ErrorAction SilentlyContinue
exit 1
