<#
    Builds LAME's MP3 encoder (libmp3lame, version 3.100) for the phone, from the unmodified
    official source, with the NDK's compiler. The result is one shared library per processor:

      <tools>\b\lame\arm64-v8a\libmp3lame.so    the phone
      <tools>\b\lame\x86_64\libmp3lame.so       the hidden test phone on the PC

    build-apk.ps1 runs this and packs both into the APK beside the app. Neither LAME's source nor
    what is built from it goes into git (the .gitignore keeps *.so out).

    The source is LAME's own release from SourceForge, checked against the SHA-1 SourceForge
    publishes for it before it is unpacked. LAME's own configure script is not run (it needs a Unix
    shell): the few settings it would have found are written below as config.h, by hand.

    Licence: LAME is under the GNU Library General Public License, version 2 or later. It is linked
    as a separate shared library, unchanged, so it can be replaced. The app's About box says so.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\build-lame.ps1 [-Force]
    Exit:   0 = both libraries are there; 1 = a step failed
#>
param([switch]$Force)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
if (-not (Test-Path (Join-Path $tools 'env.ps1'))) { Write-Host "No tools at $tools - run scripts\android\setup-tools.ps1 first."; exit 1 }
. (Join-Path $tools 'env.ps1')

$Version  = '3.100'
$Url      = "https://downloads.sourceforge.net/project/lame/lame/$Version/lame-$Version.tar.gz"
$Sha1     = '64c53b1a4d493237cef5e74944912cd9f98e618d'      # what SourceForge lists for lame-3.100.tar.gz
$Ndk      = Join-Path $env:ANDROID_HOME 'ndk\30.0.16248370'
$Clang    = Join-Path $Ndk 'toolchains\llvm\prebuilt\windows-x86_64\bin\clang.exe'
$Out      = Join-Path $tools 'b\lame'
$Abis     = [ordered]@{ 'arm64-v8a' = 'aarch64-linux-android33'; 'x86_64' = 'x86_64-linux-android33' }

if (-not (Test-Path $Clang)) { Write-Host "No NDK compiler at $Clang - run setup-tools.ps1 -WithNdk first."; exit 1 }

$have = $true
foreach ($abi in $Abis.Keys) { if (-not (Test-Path (Join-Path $Out "$abi\libmp3lame.so"))) { $have = $false } }
if ($have -and -not $Force) { Write-Host "lame          have $Out (LAME $Version, arm64-v8a and x86_64)"; exit 0 }

# ---- the source: downloaded once, checked, unpacked into a folder of its own ----
$downloads = Join-Path $tools 'downloads\lame'
New-Item -ItemType Directory -Force $downloads | Out-Null
$tarball = Join-Path $downloads "lame-$Version.tar.gz"
if (-not (Test-Path $tarball)) {
    & curl.exe -sS -L --fail --retry 3 -o "$tarball.part" $Url
    if ($LASTEXITCODE -ne 0) { Write-Host "lame          FAIL  could not download $Url"; exit 1 }
    Move-Item -Force "$tarball.part" $tarball
}
$got = (Get-FileHash $tarball -Algorithm SHA1).Hash.ToLowerInvariant()
if ($got -ne $Sha1) { Write-Host "lame          FAIL  lame-$Version.tar.gz has SHA-1 $got; SourceForge lists $Sha1"; exit 1 }

$unpacked = Join-Path $downloads 'src'
if (Test-Path $unpacked) { Remove-Item -Recurse -Force $unpacked }
New-Item -ItemType Directory -Force $unpacked | Out-Null
& "$env:WINDIR\System32\tar.exe" -xzf $tarball -C $unpacked
if ($LASTEXITCODE -ne 0) { Write-Host 'lame          FAIL  could not unpack the source'; exit 1 }
$src = Join-Path $unpacked "lame-$Version"

# ---- config.h: what configure would have found on Android ----
$config = Join-Path $Out 'config'
New-Item -ItemType Directory -Force $config | Out-Null
@'
/* config.h for LAME 3.100's libmp3lame on Android (arm64 and x86_64, clang from the NDK).
   Written by Benchmix's scripts/android/build-lame.ps1 in place of running configure. */
#ifndef LAME_CONFIG_H
#define LAME_CONFIG_H

#define STDC_HEADERS 1
#define HAVE_ERRNO_H 1
#define HAVE_FCNTL_H 1
#define HAVE_INTTYPES_H 1
#define HAVE_STDINT_H 1
#define HAVE_LIMITS_H 1
#define HAVE_STDLIB_H 1
#define HAVE_STRING_H 1
#define HAVE_STRINGS_H 1
#define HAVE_UNISTD_H 1
#define HAVE_SYS_STAT_H 1
#define HAVE_SYS_TYPES_H 1
#define HAVE_STRCHR 1
#define HAVE_MEMCPY 1
#define HAVE_INT8_T 1
#define HAVE_INT16_T 1
#define HAVE_INT32_T 1
#define HAVE_INT64_T 1
#define HAVE_UINT8_T 1
#define HAVE_UINT16_T 1
#define HAVE_UINT32_T 1
#define HAVE_UINT64_T 1

typedef float ieee754_float32_t;
typedef double ieee754_float64_t;
typedef long double ieee854_float80_t;

#define SIZEOF_SHORT 2
#define SIZEOF_UNSIGNED_SHORT 2
#define SIZEOF_INT 4
#define SIZEOF_UNSIGNED_INT 4
#define SIZEOF_LONG 8
#define SIZEOF_UNSIGNED_LONG 8
#define SIZEOF_LONG_LONG 8
#define SIZEOF_UNSIGNED_LONG_LONG 8
#define SIZEOF_FLOAT 4
#define SIZEOF_DOUBLE 8

/* Both processors are IEEE 754 and little-endian: LAME's faster paths for that. */
#define TAKEHIRO_IEEE754_HACK 1
#define USE_FAST_LOG 1

#define LAME_LIBRARY_BUILD 1
#define PACKAGE "lame"
#define PACKAGE_NAME "lame"
#define PACKAGE_VERSION "3.100"
#define VERSION "3.100"

#endif
'@ | Set-Content -Path (Join-Path $config 'config.h') -Encoding ascii

# ---- compile and link, once per processor ----
# Every libmp3lame source but the decoder hook (mpglib is not built) and the x86 vector code.
$sources = Get-ChildItem (Join-Path $src 'libmp3lame') -Filter '*.c' | Where-Object { $_.Name -ne 'mpglib_interface.c' }
$log = Join-Path $tools 'logs\build-lame.log'
Set-Content -Path $log -Value "LAME $Version, $(Get-Date -Format s)" -Encoding utf8

# NDEBUG takes assert() out, and with it the source file's full path, which would otherwise be
# written into the library: release builds carry no folder of this machine (as build-apk.ps1 checks).
$common = @('-O2', '-fPIC', '-w', '-DHAVE_CONFIG_H', '-DNDEBUG',
            "-I$config", "-I$(Join-Path $src 'include')", "-I$(Join-Path $src 'libmp3lame')",
            "-ffile-prefix-map=$src=lame-$Version", "-ffile-prefix-map=$config=config")

foreach ($abi in $Abis.Keys) {
    $target = $Abis[$abi]
    $objDir = Join-Path $Out "obj\$abi"
    if (Test-Path $objDir) { Remove-Item -Recurse -Force $objDir }
    New-Item -ItemType Directory -Force $objDir, (Join-Path $Out $abi) | Out-Null
    $objects = @()
    foreach ($c in $sources) {
        $o = Join-Path $objDir ($c.BaseName + '.o')
        $output = & $Clang "--target=$target" @common -c $c.FullName -o $o 2>&1
        if ($output) { Add-Content -Path $log -Value $output -Encoding utf8 }
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $o)) { Write-Host "lame          FAIL  $abi : $($c.Name) did not compile. The log: $log"; exit 1 }
        $objects += $o
    }
    $so = Join-Path $Out "$abi\libmp3lame.so"
    $output = & $Clang "--target=$target" -shared -o $so @objects -lm '-Wl,-soname,libmp3lame.so' '-Wl,-z,max-page-size=16384' '-Wl,--build-id=none' '-Wl,-s' 2>&1
    if ($output) { Add-Content -Path $log -Value $output -Encoding utf8 }
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $so)) { Write-Host "lame          FAIL  $abi : the library did not link. The log: $log"; exit 1 }

    # Nothing of this machine's folders in what goes into the APK.
    $bytes = [System.IO.File]::ReadAllBytes($so)
    $text = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)
    foreach ($needle in @($env:USERPROFILE, ($env:USERPROFILE -replace '\\', '/'), $env:USERNAME)) {
        if ($text.IndexOf($needle, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) { Write-Host "lame          FAIL  $abi : the library holds $needle"; Remove-Item $so; exit 1 }
    }
    Write-Host ("lame          built {0} ({1:N0} bytes)" -f $so, (Get-Item $so).Length)
}
exit 0
