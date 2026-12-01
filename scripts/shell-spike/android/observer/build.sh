#!/usr/bin/env bash
set -euo pipefail

if [ "$#" != 1 ]; then
  echo "Usage: build.sh /path/to/observer.apk" >&2
  exit 2
fi
out=$(realpath -m "$1")
src=$(cd "$(dirname "$0")" && pwd)
tempdir=$(mktemp -d)
trap 'rm -rf "$tempdir"' EXIT
: "${ANDROID_SDK_ROOT:?Set ANDROID_SDK_ROOT to the local Android SDK}"
: "${JAVA_HOME:?Set JAVA_HOME to the local JDK}"
bt="$ANDROID_SDK_ROOT/build-tools/36.0.0"
platform="$ANDROID_SDK_ROOT/platforms/android-36/android.jar"
export PATH="$JAVA_HOME/bin:$PATH"

cd "$tempdir"
mkdir classes dex
"$bt/aapt2" compile --dir "$src/res" -o res.zip
"$bt/aapt2" link -I "$platform" --manifest "$src/AndroidManifest.xml" -o unsigned.apk res.zip
javac -source 8 -target 8 -classpath "$platform" -d classes "$src/src/io/honua/spikefocus/FocusObserver.java"
"$bt/d8" --min-api 26 --lib "$platform" --output dex classes/io/honua/spikefocus/FocusObserver.class
jar uf unsigned.apk -C dex classes.dex
"$bt/zipalign" -f 4 unsigned.apk aligned.apk
keytool -genkeypair -keystore debug.jks -alias observer -storepass android -keypass android -keyalg RSA -validity 30 -dname CN=SpikeObserver
"$bt/apksigner" sign --ks debug.jks --ks-pass pass:android --out "$out" aligned.apk
