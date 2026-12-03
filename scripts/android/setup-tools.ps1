<#
    Puts everything that builds Benchmix for Android into ONE folder, from the publishers' own
    servers, without admin rights and without changing Windows: no installer runs, nothing is added
    to PATH or the registry. Deleting the folder removes all of it.

      - a private copy of the .NET SDK, with the Android workload (Microsoft)
      - Microsoft's build of OpenJDK (Microsoft)
      - the Android SDK: command-line tools, platform 36, build-tools, platform-tools (Google)
      - with -WithEmulator: the emulator and an Android 16 image, for a test phone that runs with
        no window and no sound (scripts/android/phone-start.ps1)
      - with -WithNdk: the NDK, whose compiler builds LAME (scripts/android/build-lame.ps1)

    Why a private .NET SDK: the one in Program Files can only take a workload through an installer
    that asks for admin rights on screen. The desktop build keeps using the installed SDK; this
    one is never on PATH.

    Every download is checked against the checksum its publisher gives before it is unpacked.
    The script can be run again: what is already there is kept.

    Google's Android SDK licence has to be accepted before its packages download. That is the
    owner's decision, not a script's: pass -AcceptAndroidSdkLicence only when they have said yes.

    Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\android\setup-tools.ps1 -AcceptAndroidSdkLicence [-WithEmulator] [-WithNdk]
    Folder: $env:BENCHMIX_ANDROID_TOOLS, or <user folder>\Benchmix-Android-Tools
    Exit:   0 = everything asked for is in place; 1 = a step failed (the log says which)
#>
param(
    [string]$Tools = $(if ($env:BENCHMIX_ANDROID_TOOLS) { $env:BENCHMIX_ANDROID_TOOLS } else { Join-Path $env:USERPROFILE 'Benchmix-Android-Tools' }),
    [switch]$AcceptAndroidSdkLicence,
    [switch]$WithEmulator,
    [switch]$WithNdk
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# ---- what is installed, pinned ---------------------------------------------------------------
$DotnetSdk     = '10.0.404'
$DotnetUrl     = "https://builds.dotnet.microsoft.com/dotnet/Sdk/$DotnetSdk/dotnet-sdk-$DotnetSdk-win-x64.zip"
$DotnetSha512  = '330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee'
$JdkUrl        = 'https://aka.ms/download-jdk/microsoft-jdk-17-windows-x64.zip'      # its checksum file is fetched beside it
$CmdToolsZip   = 'commandlinetools-win-13114758_latest.zip'                           # cmdline-tools 19.0, the one the workload names
$CmdToolsSha1  = '54a582f3bf73e04253602f2d1c80bd5868aac115'
$SdkPackages   = @('platform-tools', 'platforms;android-36', 'build-tools;36.0.0')
$EmulatorImage = 'system-images;android-36;google_apis;x86_64'
$NdkPackage    = 'ndk;30.0.16248370'
$PhoneName     = 'bmx36'

foreach ($d in 'downloads\dotnet', 'downloads\jdk', 'downloads\cmdline-tools', 'logs', 'signing', 'b', 'android-user', 'avd') {
    New-Item -ItemType Directory -Force (Join-Path $Tools $d) | Out-Null
}
$Log = Join-Path $Tools 'logs\setup.log'
function Say([string]$text) {
    $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $text
    Add-Content -Path $Log -Value $line -Encoding utf8
    Write-Host $line
}
function Fetch([string]$url, [string]$path) {
    if (Test-Path $path) { Say "have $(Split-Path $path -Leaf)"; return }
    Say "download $url"
    & curl.exe -sS -L --fail --retry 3 -o "$path.part" $url
    if ($LASTEXITCODE -ne 0) { throw "download failed ($LASTEXITCODE): $url" }
    Move-Item -Force "$path.part" $path
}
function Check([string]$path, [string]$algorithm, [string]$expected) {
    $got = (Get-FileHash -Path $path -Algorithm $algorithm).Hash.ToLowerInvariant()
    if ($got -ne $expected.ToLowerInvariant()) { throw "$(Split-Path $path -Leaf): $algorithm is $got, the publisher says $expected" }
    Say "checksum ok ($algorithm) $(Split-Path $path -Leaf)"
}
function Unzip([string]$zip, [string]$into) {
    New-Item -ItemType Directory -Force $into | Out-Null
    & "$env:WINDIR\System32\tar.exe" -xf $zip -C $into
    if ($LASTEXITCODE -ne 0) { throw "could not unpack $(Split-Path $zip -Leaf)" }
}

try {
    Say "---- setup into $Tools"

    # ---- .NET SDK and the Android workload ----
    $dotnet = Join-Path $Tools 'dotnet\dotnet.exe'
    if (-not (Test-Path $dotnet)) {
        $zip = Join-Path $Tools "downloads\dotnet\dotnet-sdk-$DotnetSdk-win-x64.zip"
        Fetch $DotnetUrl $zip
        Check $zip 'SHA512' $DotnetSha512
        Say 'unpack the .NET SDK'
        Unzip $zip (Join-Path $Tools 'dotnet')
    }
    $env:DOTNET_ROOT = Join-Path $Tools 'dotnet'
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    Say ".NET SDK: $(& $dotnet --version)"
    $workloads = (& $dotnet workload list) -join "`n"
    if ($workloads -notmatch '(?m)^android\s') {
        Say 'install the android workload (Microsoft, through NuGet)'
        & $dotnet workload install android 2>&1 | ForEach-Object { Add-Content -Path $Log -Value "    $_" -Encoding utf8 }
        if ($LASTEXITCODE -ne 0) { throw "dotnet workload install android exited $LASTEXITCODE" }
        $workloads = (& $dotnet workload list) -join "`n"
    }
    Say ("workload: " + (($workloads -split "`n" | Where-Object { $_ -match '^android\s' }) -join ' ').Trim())

    # ---- JDK ----
    $java = Join-Path $Tools 'jdk\bin\java.exe'
    if (-not (Test-Path $java)) {
        $zip = Join-Path $Tools 'downloads\jdk\microsoft-jdk-17-windows-x64.zip'
        $sum = "$zip.sha256sum.txt"
        Fetch $JdkUrl $zip
        Fetch "$JdkUrl.sha256sum.txt" $sum
        Check $zip 'SHA256' ((Get-Content $sum -Raw).Trim() -split '\s+')[0]
        Say 'unpack the JDK'
        $tmp = Join-Path $Tools 'downloads\jdk\unpacked'
        if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
        Unzip $zip $tmp
        $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1      # the zip holds one folder, jdk-17.x.y+z
        if (Test-Path (Join-Path $Tools 'jdk')) { Remove-Item -Recurse -Force (Join-Path $Tools 'jdk') }
        Move-Item $inner.FullName (Join-Path $Tools 'jdk')
        Remove-Item -Recurse -Force $tmp
    }
    $env:JAVA_HOME = Join-Path $Tools 'jdk'
    Say ("JDK: " + ((Get-Content (Join-Path $Tools 'jdk\release') | Where-Object { $_ -match '^JAVA_VERSION=' }) -replace 'JAVA_VERSION=', '' -replace '"', ''))

    # ---- Android SDK ----
    $sdk = Join-Path $Tools 'android-sdk'
    $sdkmanager = Join-Path $sdk 'cmdline-tools\latest\bin\sdkmanager.bat'
    if (-not (Test-Path $sdkmanager)) {
        $zip = Join-Path $Tools "downloads\cmdline-tools\$CmdToolsZip"
        Fetch "https://dl.google.com/android/repository/$CmdToolsZip" $zip
        Check $zip 'SHA1' $CmdToolsSha1
        Say 'unpack the Android command-line tools'
        $tmp = Join-Path $Tools 'downloads\cmdline-tools\unpacked'
        if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
        Unzip $zip $tmp
        New-Item -ItemType Directory -Force (Join-Path $sdk 'cmdline-tools') | Out-Null
        Move-Item (Join-Path $tmp 'cmdline-tools') (Join-Path $sdk 'cmdline-tools\latest')   # where sdkmanager expects to live
        Remove-Item -Recurse -Force $tmp
    }
    $env:ANDROID_HOME = $sdk
    $env:ANDROID_SDK_ROOT = $sdk
    $env:ANDROID_USER_HOME = Join-Path $Tools 'android-user'
    $env:ANDROID_AVD_HOME = Join-Path $Tools 'avd'

    $licence = Join-Path $sdk 'licenses\android-sdk-license'
    if (-not (Test-Path $licence)) {
        if (-not $AcceptAndroidSdkLicence) { throw "Google's Android SDK licence has not been accepted. Run again with -AcceptAndroidSdkLicence once the owner has said yes." }
        Say "accept Google's Android SDK licences (the owner approved it)"
        $yes = Join-Path $Tools 'logs\yes.txt'
        Set-Content -Path $yes -Value (@('y') * 60) -Encoding ascii
        & cmd.exe /c "`"$sdkmanager`" --sdk_root=`"$sdk`" --licenses < `"$yes`"" 2>&1 | Select-Object -Last 3 | ForEach-Object { Add-Content -Path $Log -Value "    $_" -Encoding utf8 }
        if (-not (Test-Path $licence)) { throw 'the licences were not accepted (sdkmanager wrote no licence file)' }
    }

    function Install-SdkPackage([string[]]$packages) {
        foreach ($p in $packages) {
            $dir = Join-Path $sdk ($p -replace ';', '\')
            if ($p -eq 'ndk;30.0.16248370') { $dir = Join-Path $sdk 'ndk\30.0.16248370' }
            if (Test-Path $dir) { Say "have $p"; continue }
            Say "install $p (Google, through sdkmanager)"
            & cmd.exe /c "`"$sdkmanager`" --sdk_root=`"$sdk`" `"$p`"" 2>&1 | Select-Object -Last 2 | ForEach-Object { Add-Content -Path $Log -Value "    $_" -Encoding utf8 }
            if (-not (Test-Path $dir)) { throw "sdkmanager did not install $p" }
        }
    }
    Install-SdkPackage $SdkPackages

    if ($WithEmulator) {
        Install-SdkPackage @('emulator', $EmulatorImage)
        $avd = Join-Path $Tools "avd\$PhoneName.ini"
        if (-not (Test-Path $avd)) {
            Say "create the test phone ($PhoneName)"
            $avdmanager = Join-Path $sdk 'cmdline-tools\latest\bin\avdmanager.bat'
            & cmd.exe /c "echo no| `"$avdmanager`" create avd -n $PhoneName -k `"$EmulatorImage`" --force" 2>&1 | Select-Object -Last 3 | ForEach-Object { Add-Content -Path $Log -Value "    $_" -Encoding utf8 }
            if (-not (Test-Path $avd)) { throw 'avdmanager did not create the test phone' }
            # The Galaxy A54's screen: 1080 x 2340 at 420 dpi. No sound hardware at all.
            $config = Join-Path $Tools "avd\$PhoneName.avd\config.ini"
            $lines = Get-Content $config | Where-Object { $_ -notmatch '^(hw\.lcd\.(width|height|density)|hw\.ramSize|hw\.audioInput|hw\.audioOutput|hw\.keyboard|disk\.dataPartition\.size|showDeviceFrame)\s*=' }
            $lines += 'hw.lcd.width = 1080', 'hw.lcd.height = 2340', 'hw.lcd.density = 420', 'hw.ramSize = 2048', 'hw.audioInput = no',
                      'hw.audioOutput = no', 'hw.keyboard = yes', 'disk.dataPartition.size = 4G', 'showDeviceFrame = no'
            Set-Content -Path $config -Value $lines -Encoding ascii
        }
    }
    if ($WithNdk) { Install-SdkPackage @($NdkPackage) }

    # ---- what the other scripts dot-source ----
    $envFile = Join-Path $Tools 'env.ps1'
    @'
# Dot-source this to use the Benchmix Android tools kept in this one folder. Nothing here is
# installed into Windows; deleting this folder removes all of it.
#
# adb runs on its own port and does not look for emulators by itself, so it can never see, or be
# seen by, another project's test phone that uses adb's defaults (5037, and emulator ports 5554-5585).
$BmxTools = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:BENCHMIX_ANDROID_TOOLS = $BmxTools
$env:DOTNET_ROOT = "$BmxTools\dotnet"
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:JAVA_HOME = "$BmxTools\jdk"
$env:ANDROID_HOME = "$BmxTools\android-sdk"
$env:ANDROID_SDK_ROOT = "$BmxTools\android-sdk"
$env:ANDROID_USER_HOME = "$BmxTools\android-user"
$env:ANDROID_AVD_HOME = "$BmxTools\avd"
$env:ANDROID_ADB_SERVER_PORT = '5038'
$env:ADB_LOCAL_TRANSPORT_MAX_PORT = '5553'
$env:ADB_MDNS = '0'
$env:ADB_MDNS_AUTO_CONNECT = '0'
$env:BENCHMIX_ANDROID_OUT = "$BmxTools\b\"
$BmxDotnet = "$BmxTools\dotnet\dotnet.exe"
$BmxAdb = "$BmxTools\android-sdk\platform-tools\adb.exe"
'@ | Set-Content -Path $envFile -Encoding utf8

    Say '---- done'
    exit 0
}
catch {
    Say "FAILED: $($_.Exception.Message)"
    exit 1
}
