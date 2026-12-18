#!/usr/bin/env bash
# The Linux twin of build-lame.ps1, for GitHub's build machines (.github/workflows/phone.yml):
# LAME 3.100's libmp3lame from the unmodified official source, with the NDK's clang, one shared
# library per processor, same config.h, same sources, same flags.
#
# Usage:  scripts/android/build-lame.sh <ndk-folder> <out-folder>
# Writes: <out>/arm64-v8a/libmp3lame.so and <out>/x86_64/libmp3lame.so
set -euo pipefail

ndk="$1"
out="$(mkdir -p "$2" && cd "$2" && pwd)"
version=3.100
sha1=64c53b1a4d493237cef5e74944912cd9f98e618d   # what SourceForge lists for lame-3.100.tar.gz
url="https://downloads.sourceforge.net/project/lame/lame/$version/lame-$version.tar.gz"
clang="$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin/clang"
[ -x "$clang" ] || { echo "lame          FAIL  no NDK compiler at $clang"; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
curl -sS -L --fail --retry 3 -o "$work/lame.tar.gz" "$url"
got="$(sha1sum "$work/lame.tar.gz" | cut -d' ' -f1)"
[ "$got" = "$sha1" ] || { echo "lame          FAIL  lame-$version.tar.gz has SHA-1 $got; SourceForge lists $sha1"; exit 1; }
tar -xzf "$work/lame.tar.gz" -C "$work"
src="$work/lame-$version"

# config.h: taken from build-lame.ps1, so the two builds cannot drift apart.
config="$out/config"
mkdir -p "$config"
script_dir="$(cd "$(dirname "$0")" && pwd)"
awk '/^@'"'"'\r?$/{inside=1; next} /^'"'"'@/{inside=0} inside' "$script_dir/build-lame.ps1" | tr -d '\r' > "$config/config.h"
grep -q 'TAKEHIRO_IEEE754_HACK' "$config/config.h" || { echo "lame          FAIL  could not read config.h out of build-lame.ps1"; exit 1; }

common=(-O2 -fPIC -w -DHAVE_CONFIG_H -DNDEBUG "-I$config" "-I$src/include" "-I$src/libmp3lame"
        "-ffile-prefix-map=$src=lame-$version" "-ffile-prefix-map=$config=config")

for pair in arm64-v8a:aarch64-linux-android33 x86_64:x86_64-linux-android33; do
    abi="${pair%%:*}"; target="${pair#*:}"
    obj="$work/obj/$abi"
    mkdir -p "$obj" "$out/$abi"
    objects=()
    for c in "$src"/libmp3lame/*.c; do
        [ "$(basename "$c")" = mpglib_interface.c ] && continue
        o="$obj/$(basename "${c%.c}").o"
        "$clang" "--target=$target" "${common[@]}" -c "$c" -o "$o"
        objects+=("$o")
    done
    so="$out/$abi/libmp3lame.so"
    "$clang" "--target=$target" -shared -o "$so" "${objects[@]}" -lm -Wl,-soname,libmp3lame.so \
        -Wl,-z,max-page-size=16384 -Wl,--build-id=none -Wl,-s
    if grep -q -a "$HOME" "$so"; then echo "lame          FAIL  $abi : the library holds $HOME"; rm -f "$so"; exit 1; fi
    echo "lame          built $abi ($(stat -c %s "$so") bytes)"
done
