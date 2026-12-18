<#
    Builds Benchmix for Android into one signed APK, with the private tools from setup-tools.ps1.

    Every build is signed with the same key, so each one installs over the one before and the
    projects on the phone are kept. The key is made here the first time, with the JDK's keytool,
    and lives OUTSIDE the repository, in <tools>\signing\, beside a file holding its password.
    Neither is ever printed. Lose that folder and the next build can only be installed after
    removing the app from the phone, which removes its projects.

    After the build:
      - the APK's signature is verified (apksigner) and must be the key's;
      - the APK and the assemblies packed into it are searched for this machine's user folder,
        as scripts/verify-exe.ps1 does for the desktop exe. The repository is public and so,
        potentially, is anything built from it.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\build-apk.ps1 [-Version 1.1.0-beta] [-Build 1] [-Quick]
            -Version: the three-part number the app shows, "-beta" while it is being tried out
            (the app shows "1.1.0 beta"). Dated versions (2026.12.05) were used until 2026-12-17.
            -Build: the build of the day, the last two digits of the version code. A second release
            on the same day needs -Build 2, or its code is the first one's (1.1.0-beta and the
            first 1.2.0-beta build were both 26121701). It is added to the name ("2026.12.05.2")
            only for a dated version; a three-part version keeps its name.
            -Quick: the test phone's processor only and no ahead-of-time compile. For trying a
            change on the hidden phone; never an APK to hand over.
    Prints: the path of the signed APK on its last line.
    Exit:   0 = built, signed, verified and clean; 1 = any of those failed
#>
param(
    [string]$Version = (Get-Date -Format 'yyyy.MM.dd'),
    [int]$Build = 1,
    [switch]$Quick
)

$ErrorActionPreference = 'Stop'
$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
if (-not (Test-Path (Join-Path $tools 'env.ps1'))) { Write-Host "No tools at $tools - run scripts\android\setup-tools.ps1 first."; exit 1 }
. (Join-Path $tools 'env.ps1')
$repo = Split-Path (Split-Path $PSScriptRoot)
$project = Join-Path $repo 'src\Benchmix.Android\Benchmix.Android.csproj'

# Runs a tool with its output in a file. Windows PowerShell 5.1 turns anything a program writes to
# its error stream into an error of its own, and keytool and apksigner write their progress there.
function Invoke-Tool([string]$exe, [string[]]$arguments, [string]$logPath) {
    $quoted = $arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }
    $p = Start-Process -FilePath $exe -ArgumentList $quoted -NoNewWindow -Wait -PassThru `
                       -RedirectStandardOutput $logPath -RedirectStandardError "$logPath.err"
    return $p.ExitCode
}

# ---- the signing key: made once, kept outside the repository ----
$signing = Join-Path $tools 'signing'
$keystore = Join-Path $signing 'benchmix.keystore'
$passFile = Join-Path $signing 'benchmix.keystore.pass'
New-Item -ItemType Directory -Force $signing | Out-Null
if (-not (Test-Path $keystore)) {
    $bytes = New-Object byte[] 24
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    # Two lines, the same: apksigner reads the store's password from the first line of the file and
    # the key's from the second when both are given the one file. keytool reads the first.
    $secret = [Convert]::ToBase64String($bytes).Replace('/', 'x').Replace('+', 'y').Replace('=', '')
    [System.IO.File]::WriteAllText($passFile, "$secret`n$secret`n")
    $keytool = Join-Path $env:JAVA_HOME 'bin\keytool.exe'
    Invoke-Tool $keytool @('-genkeypair', '-keystore', $keystore, '-alias', 'benchmix', '-keyalg', 'RSA', '-keysize', '4096',
        '-validity', '20000', '-storepass:file', $passFile, '-keypass:file', $passFile, '-dname', 'CN=Benchmix') `
        (Join-Path $tools 'logs\keytool.log') | Out-Null
    if (-not (Test-Path $keystore)) { Write-Host 'keytool did not make the signing key.'; exit 1 }
    Write-Host "made the signing key: $keystore (keep this folder: every later build must be signed with it)"
}

# Version code: yyMMdd and a two-digit build of the day, so every APK handed over is newer than the last.
# From 2026-12-17 the version a person sees is a three-part number ("1.1.0", "1.1.0-beta"); the code
# still comes from the day it was built, so it keeps climbing above the dated builds' 2512xxxx.
$stamp = if ($Version -match '^\d{4}\.\d\d\.\d\d') { [datetime]::ParseExact($Version.Substring(0, 10), 'yyyy.MM.dd', $null) } else { Get-Date }
$code = [int]($stamp.ToString('yyMMdd')) * 100 + [Math]::Min(99, [Math]::Max(1, $Build))
$shown = "$Version$(if ($Build -gt 1 -and $Version -match '^\d{4}\.\d\d\.\d\d') { ".$Build" })"

$buildArgs = @('publish', $project, '-c', 'Release', '-nologo', '-v', 'q', '-nodeReuse:false',
    '-p:UseSharedCompilation=false',
    "-p:AndroidSdkDirectory=$env:ANDROID_HOME", "-p:JavaSdkDirectory=$env:JAVA_HOME",
    "-p:ApplicationDisplayVersion=$shown", "-p:ApplicationVersion=$code",
    '-p:AndroidKeyStore=true', "-p:AndroidSigningKeyStore=$keystore", '-p:AndroidSigningKeyAlias=benchmix',
    "-p:AndroidSigningStorePass=file:$passFile", "-p:AndroidSigningKeyPass=file:$passFile")
if ($Quick) { $buildArgs += '-p:RuntimeIdentifiers=android-x64', '-p:RunAOTCompilation=false' }

# The MP3 the self-check measures the phone's decoder with: made once, by the desktop's tools.
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'make-fixtures.ps1')
if ($LASTEXITCODE -ne 0) { exit 1 }

# LAME's MP3 encoder, built once from its official source with the NDK, packed beside the app.
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'build-lame.ps1')
if ($LASTEXITCODE -ne 0) { exit 1 }
$buildArgs += "-p:BenchmixLameDir=$(Join-Path $tools 'b\lame')\"

# Always from clean. A build on top of an earlier one can keep the old table of which C# methods
# Android may call (found 2026-12-02: the app then dies at start with "No implementation found for
# ... n_onCreate"), and nothing in the build says so.
foreach ($stale in 'obj\Benchmix.Android', 'bin\Benchmix.Android', 'publish\Benchmix.Android') {
    $path = Join-Path $env:BENCHMIX_ANDROID_OUT $stale
    if (Test-Path $path) { Remove-Item -Recurse -Force $path }
}

$log = Join-Path $tools 'logs\build-apk.log'
$exit = Invoke-Tool $BmxDotnet $buildArgs $log
Get-Content $log, "$log.err" -ErrorAction SilentlyContinue | Where-Object { $_ -match '(: error |error [A-Z]+\d+|Build FAILED)' } |
    ForEach-Object { $_ -replace '\s*\[[^\]]*\.csproj[^\]]*\]\s*$', '' } | Select-Object -Unique -First 40
if ($exit -ne 0) { Write-Host "BUILD FAILED (exit $exit). The whole log: $log"; exit 1 }

$out = $env:BENCHMIX_ANDROID_OUT
$apk = Get-ChildItem (Join-Path $out 'publish') -Recurse -Filter '*-Signed.apk' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $apk) { $apk = Get-ChildItem (Join-Path $out 'bin') -Recurse -Filter '*-Signed.apk' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 }
if (-not $apk) { Write-Host "The build made no signed APK under $out."; exit 1 }

# ---- the signature is the key's ----
$apksigner = Get-ChildItem (Join-Path $env:ANDROID_HOME 'build-tools') -Recurse -Filter 'apksigner.jar' | Sort-Object FullName -Descending | Select-Object -First 1
$signLog = Join-Path $tools 'logs\apksigner.log'
$exit = Invoke-Tool (Join-Path $env:JAVA_HOME 'bin\java.exe') @('-jar', $apksigner.FullName, 'verify', '--print-certs', $apk.FullName) $signLog
$verified = (Get-Content $signLog -ErrorAction SilentlyContinue) -join "`n"
if ($exit -ne 0 -or $verified -notmatch 'CN=Benchmix') { Write-Host "SIGNATURE: not verified as the Benchmix key.`n$verified"; exit 1 }
$digest = ([regex]::Match($verified, 'certificate SHA-256 digest: ([0-9a-f]+)')).Groups[1].Value
Write-Host "signature     PASS  signed by CN=Benchmix, certificate SHA-256 $digest"

# ---- no trace of this machine's user folder ----
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Holds([byte[]]$data, [string]$text) {
    foreach ($enc in [System.Text.Encoding]::UTF8, [System.Text.Encoding]::Unicode) {
        $needle = $enc.GetBytes($text)
        $hay = [System.Text.Encoding]::GetEncoding(28591).GetString($data)
        if ($hay.IndexOf([System.Text.Encoding]::GetEncoding(28591).GetString($needle), [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}
$needles = @($env:USERPROFILE, ($env:USERPROFILE -replace '\\', '/'), $env:USERNAME) | Select-Object -Unique
$carriers = @()
$zip = [System.IO.Compression.ZipFile]::OpenRead($apk.FullName)
try {
    foreach ($entry in $zip.Entries) {
        if ($entry.Length -eq 0) { continue }
        $stream = $entry.Open(); $memory = New-Object System.IO.MemoryStream
        $stream.CopyTo($memory); $stream.Dispose()
        $data = $memory.ToArray()
        foreach ($n in $needles) { if (Holds $data $n) { $carriers += "$($entry.FullName) [$n]"; break } }
    }
} finally { $zip.Dispose() }
# The managed assemblies are packed compressed inside the APK (libassembly-store.so), where a search cannot
# see into them: search them as they went in, after linking.
$entries = 0
$zip = [System.IO.Compression.ZipFile]::OpenRead($apk.FullName); try { $entries = $zip.Entries.Count } finally { $zip.Dispose() }
$packed = @(Get-ChildItem (Join-Path $out 'obj\Benchmix.Android') -Directory -Filter 'release_android-*' -ErrorAction SilentlyContinue | ForEach-Object {
    $shrunk = Join-Path $_.FullName 'linked\shrunk'
    $linked = Join-Path $_.FullName 'linked'
    Get-ChildItem $(if (Test-Path $shrunk) { $shrunk } else { $linked }) -Filter '*.dll' -ErrorAction SilentlyContinue
} | Where-Object { $_.LastWriteTime -gt (Get-Date).AddHours(-2) })
if ($packed.Count -eq 0) { Write-Host 'user-folder   FAIL  the packed assemblies were not found, so they could not be searched'; exit 1 }
foreach ($dll in $packed) {
    $data = [System.IO.File]::ReadAllBytes($dll.FullName)
    foreach ($n in $needles) { if (Holds $data $n) { $carriers += "$($dll.Name) (packed assembly) [$n]"; break } }
}
if ($carriers.Count -gt 0) { Write-Host "user-folder   FAIL  found in: $($carriers -join '; ')"; exit 1 }
Write-Host "user-folder   PASS  nothing in the APK ($entries entries) or its $($packed.Count) packed assemblies holds $env:USERPROFILE or the user name"

Write-Host ("built         {0:N1} MB, version {1} (code {2})" -f ($apk.Length / 1MB), $shown, $code)
Write-Host $apk.FullName
exit 0
