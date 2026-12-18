<#
    Makes the one file the phone's self-check needs that the phone cannot make for itself: an MP3
    of a known tone, to measure Android's MP3 decoder against.

    The tone is the tests' own: four seconds at 44.1 kHz, 431 Hz at half scale from 0.5 s to 3.5 s
    with 10 ms ramps on and off, silence either side. It is written here as a WAV and encoded by the
    desktop's own command-line tool (tools\Benchmix.Cli, through Windows' encoder), so nothing new
    is installed for it. It is a test signal, not music; it is still left out of git with every
    other sound file, and made again when it is missing.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\make-fixtures.ps1 [-Force]
    Writes: src\Benchmix.Android\Assets\selfcheck-tone.mp3
    Exit:   0 = the fixture is there; 1 = it could not be made
#>
param([switch]$Force)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$assets = Join-Path $repo 'src\Benchmix.Android\Assets'
$mp3 = Join-Path $assets 'selfcheck-tone.mp3'
if ((Test-Path $mp3) -and -not $Force) { Write-Host "fixture       have $mp3"; exit 0 }
New-Item -ItemType Directory -Force $assets | Out-Null

Add-Type -TypeDefinition @'
using System;
using System.IO;
public static class BenchmixFixture
{
    public static void WriteTone(string path)
    {
        const int rate = 44100;
        int frames = rate * 4;
        using (var w = new BinaryWriter(File.Create(path)))
        {
            int dataBytes = frames * 4;
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + dataBytes); w.Write(new[] { 'W', 'A', 'V', 'E' });
            w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16); w.Write((short)1); w.Write((short)2);
            w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(dataBytes);
            int from = rate / 2, to = rate * 7 / 2, ramp = rate / 100;
            for (int f = 0; f < frames; f++)
            {
                short v = 0;
                if (f >= from && f < to)
                {
                    double env = Math.Min(1.0, Math.Min(f - from, to - 1 - f) / (double)ramp);
                    v = (short)Math.Round(0.5 * 32767 * env * Math.Sin(2 * Math.PI * 431 * (f - from) / rate));
                }
                w.Write(v); w.Write(v);
            }
        }
    }
}
'@

$work = Join-Path $(if ($env:TEMP) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }) 'benchmix-fixtures'
New-Item -ItemType Directory -Force $work | Out-Null
$wav = Join-Path $work 'selfcheck-tone.wav'
[BenchmixFixture]::WriteTone($wav)

# On GitHub's Linux build machines (.github/workflows/phone.yml) there is no Windows encoder: ffmpeg's
# LAME encodes it there. Either way the self-check's bounds hold (4.0 s, tone from 0.5 s).
if ($env:OS -ne 'Windows_NT') {
    & ffmpeg -nostdin -loglevel error -y -i $wav -c:a libmp3lame -b:a 192k $mp3
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $mp3)) { Write-Host 'fixture       FAIL  ffmpeg did not write the MP3'; exit 1 }
    Write-Host ("fixture       made {0} ({1:N0} bytes, ffmpeg)" -f $mp3, (Get-Item $mp3).Length)
    exit 0
}

# The desktop's own SDK builds and runs the desktop's tool: not the private one the Android build uses.
foreach ($name in 'DOTNET_ROOT', 'DOTNET_MULTILEVEL_LOOKUP') { Remove-Item "Env:\$name" -ErrorAction SilentlyContinue }
$cli = Join-Path $repo 'tools\Benchmix.Cli\Benchmix.Cli.csproj'
$log = Join-Path $work 'cli.log'
$p = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', $cli, '-c', 'Release', '--', 'excerpt', $wav, $mp3, '--seconds', '4', '--mp3') `
                   -NoNewWindow -Wait -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
if ($p.ExitCode -ne 0 -or -not (Test-Path $mp3)) {
    Write-Host "fixture       FAIL  the command-line tool did not write the MP3 (exit $($p.ExitCode)). Its log: $log"
    exit 1
}
Write-Host ("fixture       made {0} ({1:N0} bytes)" -f $mp3, (Get-Item $mp3).Length)
exit 0
