#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SDK_ROOT="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
if [[ -z "$SDK_ROOT" ]]; then
  echo "ERROR: ANDROID_HOME or ANDROID_SDK_ROOT must be set" >&2
  exit 1
fi

ANDROID_JAR="$SDK_ROOT/platforms/android-34/android.jar"
D8_BIN="$(find "$SDK_ROOT/build-tools" -name d8 | sort -V | tail -n 1)"

if [[ ! -f "$ANDROID_JAR" ]]; then
  echo "ERROR: $ANDROID_JAR not found" >&2
  exit 1
fi
if [[ -z "$D8_BIN" ]]; then
  echo "ERROR: d8 build-tool not found under $SDK_ROOT/build-tools" >&2
  exit 1
fi

BUILD_DIR="$SCRIPT_DIR/build"
DIST_DIR="$SCRIPT_DIR/../dist"
rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR/classes" "$BUILD_DIR/dex" "$DIST_DIR"

find "$SCRIPT_DIR/src" -name "*.java" > "$BUILD_DIR/sources.txt"
javac --release 11 -encoding UTF-8 -cp "$ANDROID_JAR" -d "$BUILD_DIR/classes" @"$BUILD_DIR/sources.txt"

(cd "$BUILD_DIR/classes" && jar cf "$BUILD_DIR/server.jar" .)
"$D8_BIN" --min-api 31 --lib "$ANDROID_JAR" --output "$BUILD_DIR/dex" "$BUILD_DIR/server.jar"

cp "$BUILD_DIR/dex/classes.dex" "$DIST_DIR/openmeld-server.dex"
echo "Built $DIST_DIR/openmeld-server.dex ($(wc -c < "$DIST_DIR/openmeld-server.dex") bytes)"
