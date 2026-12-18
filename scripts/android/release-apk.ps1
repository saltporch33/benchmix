<#
    Hands a built APK over: copies the signed APK that build-apk.ps1 made, under a name that says
    which build it is, to
      - the phone's pick-up folder in OneDrive ("Benchmix Android"), where the OneDrive app on the
        phone shows it, beside a short note on installing it; and
      - the project's releases\ folder, where every earlier one stays.
    Only the newest APK is kept in the pick-up folder, so there is never a question of which to tap.

    Run it only on an APK that phone-run.ps1 -SelfCheck and phone-check.ps1 have passed: this
    script copies, it does not check.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\release-apk.ps1 -Version 1.1.0-beta [-Build 1]
    Prints: where the two copies are, and the file's SHA-256
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [int]$Build = 1
)

$ErrorActionPreference = 'Stop'
$tools = if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }
$repo = Split-Path (Split-Path $PSScriptRoot)
$apk = Get-ChildItem (Join-Path $tools 'b\publish') -Recurse -Filter '*-Signed.apk' -ErrorAction SilentlyContinue |
       Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $apk) { Write-Host 'No signed APK: scripts\android\build-apk.ps1 first.'; exit 1 }
if (-not $env:OneDrive -or -not (Test-Path $env:OneDrive)) { Write-Host 'OneDrive is not set up on this PC, so there is no pick-up folder to copy to.'; exit 1 }

$name = "Benchmix-android-v$Version$(if ($Build -gt 1 -and $Version -match '^\d{4}\.\d\d\.\d\d') { ".$Build" }).apk"     # as build-apk.ps1 names it
$pickup = Join-Path $env:OneDrive 'Benchmix Android'
$releases = Join-Path $repo 'releases'
New-Item -ItemType Directory -Force $pickup, $releases | Out-Null

Copy-Item $apk.FullName (Join-Path $releases $name) -Force
Get-ChildItem $pickup -Filter 'Benchmix-android-v*.apk' | Remove-Item -Force      # the older ones are in releases\
Copy-Item $apk.FullName (Join-Path $pickup $name) -Force
Copy-Item (Join-Path $repo 'docs\ANDROID-INSTALL.md') (Join-Path $pickup 'How to install.txt') -Force

Write-Host "phone         $(Join-Path $pickup $name)"
Write-Host "kept          $(Join-Path $releases $name)"
Write-Host ("size          {0:N1} MB" -f ($apk.Length / 1MB))
Write-Host "sha256        $((Get-FileHash $apk.FullName -Algorithm SHA256).Hash.ToLower())"
exit 0
