#!/usr/bin/env bash
# The CI twin of build-apk.ps1, for GitHub's Linux machines (.github/workflows/phone.yml): one
# signed APK holding both processors, built from clean with the same MSBuild settings.
#
# Signing: with the Benchmix key from the repository's secrets (BENCHMIX_KEYSTORE_B64 and
# BENCHMIX_KEYSTORE_PASS in the environment) the APK must carry the key's own certificate, the one
# every release since v2026.12.05 has carried. Without them a throwaway key signs it: such an APK
# is for the hidden phone only, never for his phone (it could not install over his app).
#
# Usage:  scripts/android/ci-build-apk.sh <version> <version-code> <out-folder>
# Prints: the APK's path on its last line.
set -euo pipefail

version="$1"; code="$2"; out="$(mkdir -p "$3" && cd "$3" && pwd)"
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
benchmix_cert=fab924c6ba963bb37555dd6b7461e9899050c73dfaf9f37b8c9dfebe408ac378

pwsh -NoProfile -File "$here/make-fixtures.ps1"
"$here/build-lame.sh" "$ANDROID_HOME/ndk/30.0.16248370" "$out/lame"

signing="$(mktemp -d)"
trap 'rm -rf "$signing"' EXIT
keystore="$signing/benchmix.keystore"; pass="$signing/benchmix.keystore.pass"
if [ -n "${BENCHMIX_KEYSTORE_B64:-}" ] && [ -n "${BENCHMIX_KEYSTORE_PASS:-}" ]; then
    echo "$BENCHMIX_KEYSTORE_B64" | base64 -d > "$keystore"
    printf '%s\n%s\n' "$BENCHMIX_KEYSTORE_PASS" "$BENCHMIX_KEYSTORE_PASS" > "$pass"
    real=1
else
    secret="$(head -c 24 /dev/urandom | base64 | tr '/+' 'xy' | tr -d '=')"
    printf '%s\n%s\n' "$secret" "$secret" > "$pass"
    "$JAVA_HOME/bin/keytool" -genkeypair -keystore "$keystore" -alias benchmix -keyalg RSA -keysize 2048 -validity 30 \
        -storepass:file "$pass" -keypass:file "$pass" -dname 'CN=Benchmix test build' > /dev/null 2>&1
    real=0
fi

export BENCHMIX_ANDROID_OUT="$out/b/"
rm -rf "$out/b"
dotnet publish "$repo/src/Benchmix.Android/Benchmix.Android.csproj" -c Release -nologo -v q -nodeReuse:false \
    -p:UseSharedCompilation=false \
    "-p:AndroidSdkDirectory=$ANDROID_HOME" "-p:JavaSdkDirectory=$JAVA_HOME" \
    "-p:ApplicationDisplayVersion=$version" "-p:ApplicationVersion=$code" \
    -p:AndroidKeyStore=true "-p:AndroidSigningKeyStore=$keystore" -p:AndroidSigningKeyAlias=benchmix \
    "-p:AndroidSigningStorePass=file:$pass" "-p:AndroidSigningKeyPass=file:$pass" \
    "-p:BenchmixLameDir=$out/lame/"

apk="$(find "$out/b/publish" "$out/b/bin" -name '*-Signed.apk' 2>/dev/null | head -n 1)"
[ -n "$apk" ] || { echo "the build made no signed APK under $out/b"; exit 1; }

apksigner="$(ls -d "$ANDROID_HOME"/build-tools/*/ | sort -V | tail -n 1)lib/apksigner.jar"
certs="$("$JAVA_HOME/bin/java" -jar "$apksigner" verify --print-certs "$apk")"
digest="$(echo "$certs" | sed -n 's/.*certificate SHA-256 digest: \([0-9a-f]*\).*/\1/p' | head -n 1)"
if [ "$real" = 1 ]; then
    [ "$digest" = "$benchmix_cert" ] || { echo "signature     FAIL  signed with $digest, not the Benchmix key"; exit 1; }
    echo "signature     PASS  the Benchmix key (certificate SHA-256 $digest)"
    name="Benchmix-android-v$version.apk"
else
    echo "signature     a throwaway key (certificate SHA-256 $digest): for the hidden phone only"
    name="Benchmix-android-v$version-test-key.apk"
fi

cp "$apk" "$out/$name"
echo "built         $(stat -c %s "$out/$name") bytes, version $version (code $code), SHA-256 $(sha256sum "$out/$name" | cut -d' ' -f1)"
echo "$out/$name"
