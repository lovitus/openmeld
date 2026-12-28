#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SDK_ROOT="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
if [[ -z "$SDK_ROOT" ]]; then
  echo "ERROR: ANDROID_HOME or ANDROID_SDK_ROOT must be set" >&2
  exit 1
fi

ANDROID_JAR="$SDK_ROOT/platforms/android-34/android.jar"
BT_DIR="$(find "$SDK_ROOT/build-tools" -mindepth 1 -maxdepth 1 -type d | sort -V | tail -n 1)"
AAPT2="$BT_DIR/aapt2"
D8="$BT_DIR/d8"
ZIPALIGN="$BT_DIR/zipalign"
APKSIGNER="$BT_DIR/apksigner"

BUILD_DIR="$SCRIPT_DIR/build"
DIST_DIR="$SCRIPT_DIR/../dist"
rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR/compiled_res" "$BUILD_DIR/gen" "$BUILD_DIR/classes" "$BUILD_DIR/dex" "$DIST_DIR"

# 1. Compile resources & link manifest -> unsigned APK + R.java
"$AAPT2" compile --dir "$SCRIPT_DIR/res" -o "$BUILD_DIR/compiled_res/res.zip"
"$AAPT2" link \
  -I "$ANDROID_JAR" \
  --manifest "$SCRIPT_DIR/AndroidManifest.xml" \
  --java "$BUILD_DIR/gen" \
  --min-sdk-version 31 \
  --target-sdk-version 34 \
  -o "$BUILD_DIR/unaligned.apk" \
  "$BUILD_DIR/compiled_res/res.zip"

# 2. Compile Java sources + generated R.java
find "$SCRIPT_DIR/src" "$BUILD_DIR/gen" -name "*.java" > "$BUILD_DIR/sources.txt"
javac --release 11 -encoding UTF-8 -cp "$ANDROID_JAR" -d "$BUILD_DIR/classes" @"$BUILD_DIR/sources.txt"

# 3. Convert to classes.dex and add into APK
(cd "$BUILD_DIR/classes" && jar cf "$BUILD_DIR/helper.jar" .)
"$D8" --min-api 31 --lib "$ANDROID_JAR" --output "$BUILD_DIR/dex" "$BUILD_DIR/helper.jar"
(cd "$BUILD_DIR/dex" && zip -q -j "$BUILD_DIR/unaligned.apk" classes.dex)

# 4. Zipalign & sign with committed deterministic OpenMeld keystore (preserves upgrades across CI runs!)
"$ZIPALIGN" -f 4 "$BUILD_DIR/unaligned.apk" "$BUILD_DIR/aligned.apk"

KEYSTORE="$SCRIPT_DIR/openmeld-dev.p12"
if [[ ! -f "$KEYSTORE" ]]; then
  KEYSTORE="$BUILD_DIR/dev.p12"
  keytool -genkeypair \
    -storetype PKCS12 \
    -keystore "$KEYSTORE" \
    -storepass openmeld123 \
    -keypass openmeld123 \
    -alias openmeld \
    -keyalg RSA \
    -keysize 2048 \
    -validity 10000 \
    -dname "CN=OpenMeld,O=OpenMeld,C=US" >/dev/null 2>&1
fi

"$APKSIGNER" sign \
  --ks "$KEYSTORE" \
  --ks-pass pass:openmeld123 \
  --key-pass pass:openmeld123 \
  --out "$DIST_DIR/openmeld-helper.apk" \
  "$BUILD_DIR/aligned.apk"

echo "Built $DIST_DIR/openmeld-helper.apk ($(wc -c < "$DIST_DIR/openmeld-helper.apk") bytes)"
