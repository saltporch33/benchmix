<#
    Puts an APK on Benchmix's hidden test phone, starts it, and prints what it logged.

    The phone is addressed by its serial, through Benchmix's own adb server (env.ps1): nothing
    else on this PC is touched.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\phone-run.ps1 [-Apk <path>] [-SelfCheck] [-Wait 8] [-Shot <png>]
            -SelfCheck  starts the app's built-in self-check instead of its first screen, waits for
                        its verdict, and exits 0 only on PASS
            -Shot       saves what the phone's screen shows to a PNG (the phone has no window)
    Exit:   0 = started and logged no crash (and, with -SelfCheck, the verdict was PASS); 1 = otherwise
#>
param(
    [string]$Apk,
    [switch]$SelfCheck,
    [int]$Wait = 8,
    [string]$Shot,
    [switch]$NoInstall
)

$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
. (Join-Path $tools 'env.ps1')
$Serial = '127.0.0.1:5601'
$Package = 'io.github.saltporch33.benchmix'

& $BmxAdb connect $Serial 2>$null | Out-Null
if ("$(& $BmxAdb -s $Serial shell getprop sys.boot_completed 2>$null)".Trim() -ne '1') { 'The test phone is not running: scripts\android\phone-start.ps1 first.'; exit 1 }

if (-not $NoInstall) {
    if (-not $Apk) {
        $Apk = (Get-ChildItem (Join-Path $env:BENCHMIX_ANDROID_OUT 'publish') -Recurse -Filter '*-Signed.apk' -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
    }
    if (-not $Apk -or -not (Test-Path $Apk)) { 'No APK to install: scripts\android\build-apk.ps1 first.'; exit 1 }
    $installed = (& $BmxAdb -s $Serial install -r $Apk 2>&1 | Select-Object -Last 1) -join ''
    "install: $installed"
    if ($installed -notmatch 'Success') { exit 1 }
}

& $BmxAdb -s $Serial shell am force-stop $Package 2>$null | Out-Null
& $BmxAdb -s $Serial logcat -c 2>$null | Out-Null
$start = @('-s', $Serial, 'shell', 'am', 'start', '-W', '-n', "$Package/.MainActivity")
if ($SelfCheck) { $start += '--ez', 'selfcheck', 'true' }
& $BmxAdb @start 2>$null | Out-Null

$verdict = $null
$deadline = (Get-Date).AddSeconds($(if ($SelfCheck) { [Math]::Max($Wait, 90) } else { $Wait }))
do {
    Start-Sleep -Seconds 2
    $log = & $BmxAdb -s $Serial logcat -d -s 'BenchmixCheck:V' 'AndroidRuntime:E' 2>$null
    $crashed = $log | Select-String -SimpleMatch 'FATAL EXCEPTION'
    $verdict = $log | Select-String 'VERDICT' | Select-Object -Last 1
} while (-not $crashed -and ((Get-Date) -lt $deadline) -and ($SelfCheck -and -not $verdict -or -not $SelfCheck))

$log | Where-Object { $_ -match 'BenchmixCheck|FATAL|Caused by|Exception' } | Select-Object -First 60 | ForEach-Object { ($_ -replace '^\S+\s+\S+\s+\d+\s+\d+\s+', '') }

if ($Shot) {
    $remote = '/sdcard/benchmix-shot.png'
    & $BmxAdb -s $Serial shell screencap -p $remote 2>$null | Out-Null
    & $BmxAdb -s $Serial pull $remote $Shot 2>$null | Out-Null
    & $BmxAdb -s $Serial shell rm $remote 2>$null | Out-Null
    if (Test-Path $Shot) { "screen: $Shot" }
}

if ($crashed) { 'CRASHED'; exit 1 }
if ($SelfCheck) {
    if (-not $verdict) { 'NO VERDICT: the self-check did not finish in time'; exit 1 }
    if ($verdict.Line -notmatch 'VERDICT PASS') { exit 1 }
}
exit 0
