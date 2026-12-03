<#
    Stops Benchmix's test phone and its own adb server (port 5038).

    The phone is told to shut down through its own console port (5600), the way the emulator's
    documentation describes; if it will not, the one process that listens on that port and was
    started for the "bmx36" phone is ended. Nothing else on this PC is touched: never an emulator
    on other ports, never the adb server on 5037.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\phone-stop.ps1
    Exit:   0 = it is not running any more; 1 = it could not be stopped
#>
$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
. (Join-Path $tools 'env.ps1')
$ConsolePort = 5600

function Owner { (Get-NetTCPConnection -State Listen -LocalPort $ConsolePort -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess }

$owner = Owner
if ($owner) {
    # Only ever our own phone: the process on our console port must have been started for it.
    $command = (Get-CimInstance Win32_Process -Filter "ProcessId=$owner" -ErrorAction SilentlyContinue).CommandLine
    if ("$command" -notmatch 'bmx36') { "Port $ConsolePort belongs to something that is not Benchmix's test phone. Nothing was stopped."; exit 1 }

    try {
        # The console asks for the token the emulator wrote for this user, then takes commands.
        $token = (Get-Content (Join-Path $env:USERPROFILE '.emulator_console_auth_token') -ErrorAction Stop | Select-Object -First 1).Trim()
        $client = New-Object System.Net.Sockets.TcpClient('127.0.0.1', $ConsolePort)
        $stream = $client.GetStream()
        $writer = New-Object System.IO.StreamWriter($stream)
        $writer.NewLine = "`n"
        $writer.AutoFlush = $true
        Start-Sleep -Milliseconds 400
        $writer.WriteLine("auth $token")
        Start-Sleep -Milliseconds 300
        $writer.WriteLine('kill')
        Start-Sleep -Milliseconds 500
        $client.Close()
    } catch { }

    for ($i = 0; $i -lt 20 -and (Owner); $i++) { Start-Sleep -Milliseconds 500 }
    if (Owner) { Stop-Process -Id $owner -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }
}

& $BmxAdb kill-server 2>$null | Out-Null
if (Owner) { 'The test phone is still running.'; exit 1 }
'stopped'
exit 0
