#!/bin/sh
# Builds WingRackSwitch.app and the prolink-check console tool with plain swiftc, so only the
# Command Line Tools are needed (SwiftPM in some CLT installs fails to find the platform path).
#
#   ./build.sh            release build → build/WingRackSwitch.app, build/prolink-check
#   ./build.sh debug      same, without optimisation
#   ARCHS="arm64 x86_64" ./build.sh   universal binaries (default: this Mac's architecture)
set -eu
cd "$(dirname "$0")"

CONFIG="${1:-release}"
OUT=build
OBJ="$OUT/obj"
MIN_OS=13.0
ARCHS="${ARCHS:-$(uname -m)}"
VERSION="$(sed -n 's/.*<string>\([0-9.]*\)<\/string>.*/\1/p' Resources/Info.plist | head -1)"

if [ "$CONFIG" = debug ]; then OPT="-Onone -g"; else OPT="-O"; fi
SDK="$(xcrun --sdk macosx --show-sdk-path)"

mkdir -p "$OBJ"

# Logic checks first: WingCore sources and the checks in one module, run on this Mac.
echo "→ checks"
xcrun swiftc -sdk "$SDK" -swift-version 5 -Onone -o "$OBJ/wingcore-tests" Sources/WingCore/*.swift Tests/main.swift
"$OBJ/wingcore-tests"

BINS=""
for ARCH in $ARCHS; do
    A="$OBJ/$ARCH"
    mkdir -p "$A"
    SWIFTC="xcrun swiftc -sdk $SDK -target $ARCH-apple-macos$MIN_OS -swift-version 5 $OPT"

    echo "→ WingCore ($ARCH)"
    $SWIFTC -parse-as-library -module-name WingCore -emit-module -emit-module-path "$A/WingCore.swiftmodule" \
        -emit-library -static -o "$A/libWingCore.a" Sources/WingCore/*.swift

    echo "→ prolink-check ($ARCH)"
    $SWIFTC -I "$A" -L "$A" -lWingCore -o "$A/prolink-check" Sources/prolink-check/*.swift

    echo "→ WingRackSwitch ($ARCH)"
    $SWIFTC -parse-as-library -I "$A" -L "$A" -lWingCore -o "$A/WingRackSwitch" Sources/WingRackSwitch/*.swift
    BINS="$BINS $ARCH"
done

# One binary per tool, with every requested architecture inside.
lipo -create $(for a in $BINS; do echo "$OBJ/$a/prolink-check"; done) -output "$OUT/prolink-check"
lipo -create $(for a in $BINS; do echo "$OBJ/$a/WingRackSwitch"; done) -output "$OBJ/WingRackSwitch"

APP="$OUT/WingRackSwitch.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$OBJ/WingRackSwitch" "$APP/Contents/MacOS/"
cp Resources/Info.plist "$APP/Contents/"
cp Resources/AppIcon.icns Resources/MenuBarIcon.png "$APP/Contents/Resources/"
# Ad-hoc signature: enough to run locally and for SMAppService; no App Sandbox.
codesign --force --sign - --options runtime "$APP"

echo "Done: $APP (version $VERSION, $(lipo -archs "$APP/Contents/MacOS/WingRackSwitch"))"
