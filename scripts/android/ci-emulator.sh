#!/usr/bin/env bash
# The CI twin of phone-start.ps1, for GitHub's Linux machines (.github/workflows/phone.yml): makes
# the hidden test phone or tablet with the PC's settings, starts it with no window and no sound on
# the PC's ports (console 5600, adb 5601), and waits until Android has booted.
#
#   phone   "bmx36":    1080 x 2340 at 420 dpi, his phone's screen
#   tablet  "bmx36tab": 2560 x 1600 at 320 dpi, landscape its natural way up
#
# Usage:  scripts/android/ci-emulator.sh phone|tablet <log-file>
set -euo pipefail

kind="$1"; log="$2"
image='system-images;android-36;google_apis;x86_64'
sdk="${ANDROID_HOME:?}"
bin="$sdk/cmdline-tools/latest/bin"

# The AVDs' folder is named, so avdmanager and the emulator cannot disagree about it (on GitHub's
# machines avdmanager otherwise follows XDG_CONFIG_HOME).
export ANDROID_AVD_HOME="${ANDROID_AVD_HOME:-$HOME/.android/avd}"
mkdir -p "$ANDROID_AVD_HOME"
(yes 2> /dev/null || true) | "$bin/sdkmanager" --licenses > /dev/null 2>&1 || true
"$bin/sdkmanager" --install emulator platform-tools "$image" > /dev/null

if [ "$kind" = tablet ]; then
    name=bmx36tab
    hw=('hw.lcd.width = 2560' 'hw.lcd.height = 1600' 'hw.lcd.density = 320' 'hw.initialOrientation = landscape' 'hw.ramSize = 3072')
else
    name=bmx36
    hw=('hw.lcd.width = 1080' 'hw.lcd.height = 2340' 'hw.lcd.density = 420' 'hw.ramSize = 2048')
fi
echo no | "$bin/avdmanager" create avd -n "$name" -k "$image" --force > /dev/null
config="$ANDROID_AVD_HOME/$name.avd/config.ini"
[ -f "$config" ] || { echo "avdmanager did not make $name in $ANDROID_AVD_HOME"; ls -la "$ANDROID_AVD_HOME" "$HOME/.config/.android/avd" 2>&1 | head; exit 1; }
grep -Ev '^(hw\.lcd\.(width|height|density|vsync)|hw\.cpu\.ncore|hw\.ramSize|hw\.audioInput|hw\.audioOutput|hw\.keyboard|disk\.dataPartition\.size|showDeviceFrame|hw\.initialOrientation)\s*=' "$config" > "$config.new" || true
# Four cores for the device and its screen drawn 30 times a second, not 60: on GitHub's 4-core
# machines the app's playhead fell behind the device's own sound (0.86x to 0.90x of its pace,
# 2026-12-18) while the playing timeline was being drawn, all of it in software.
hw+=('hw.cpu.ncore = 4' 'hw.lcd.vsync = 30')
printf '%s\n' "${hw[@]}" 'hw.audioInput = no' 'hw.audioOutput = no' 'hw.keyboard = yes' 'disk.dataPartition.size = 4G' 'showDeviceFrame = no' >> "$config.new"
mv "$config.new" "$config"

adb="$sdk/platform-tools/adb"
"$adb" start-server > /dev/null
nohup "$sdk/emulator/emulator" -avd "$name" -ports 5600,5601 -no-window -no-audio -no-boot-anim -no-snapshot \
      -gpu swiftshader_indirect -no-metrics > "$log" 2>&1 &

for waited in $(seq 5 5 600); do
    sleep 5
    "$adb" connect 127.0.0.1:5601 > /dev/null 2>&1 || true
    if [ "$("$adb" -s 127.0.0.1:5601 shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = 1 ]; then
        echo "booted after $waited s (127.0.0.1:5601, $name, $("$adb" -s 127.0.0.1:5601 shell wm size | tr -d '\r'))"
        exit 0
    fi
done
echo "did not boot in time:"; tail -n 20 "$log"
exit 1
