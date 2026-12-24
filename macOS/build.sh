#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
payload="${1:-$PWD/payload}"
if [[ "$payload" != /* ]]; then payload="$PWD/$payload"; fi
if [[ $# == 0 && ! -d payload && -f payload.tar.gz ]]; then
    echo '16039e399426c261d909567118c6b460f43e62523eb4897f796384682609dc36  payload.tar.gz' | shasum -a 256 -c -
    tar -xzf payload.tar.gz
fi
test -r "$payload/checksums.sha256"
test -r Sources/MacEngine.swift
test -r Sources/LensOverlay.swift
test -r Sources/LensPixels.swift
(cd "$payload" && shasum -a 256 -c checksums.sha256 >/dev/null)
plutil -lint Info.plist
out="$(mktemp -d "$PWD/bundle-XXXXXXXX")"
app="$out/LocalLens.app"
bin="$app/Contents/MacOS/LocalLens"
node="$app/Contents/Helpers/node"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Helpers" "$app/Contents/Resources" "$out/LocalLens.iconset"
cp Info.plist "$app/Contents/Info.plist"
ditto "$payload/Resources" "$app/Contents/Resources"
xcrun lipo -create "$payload/node-arm64" "$payload/node-x86_64" -output "$node"
chmod 755 "$node"
xcrun swift Icon.swift "$out/LocalLens.iconset"
iconutil -c icns "$out/LocalLens.iconset" -o "$app/Contents/Resources/LocalLens.icns"
for arch in arm64 x86_64; do
    xcrun swiftc -swift-version 5 -O -whole-module-optimization -target "$arch-apple-macosx13.0" \
      -module-name LocalLens -framework AppKit -framework Vision -framework ScreenCaptureKit \
      -framework CoreVideo -framework CoreMedia -framework QuartzCore -framework Carbon -framework CoreText \
      Sources/*.swift -o "$out/lens-$arch"
done
xcrun lipo -create "$out/lens-arm64" "$out/lens-x86_64" -output "$bin"
chmod 755 "$bin"
for executable in "$node" "$bin"; do
    xcrun lipo "$executable" -verify_arch arm64 x86_64
    xcrun lipo "$executable" -archs
done
# Ad-hoc signing for testing or a locally built app. No external submission.
codesign --force --sign - --timestamp=none "$node"
codesign --force --sign - --timestamp=none "$app"
codesign --verify --deep --strict --verbose=2 "$app"
"$bin" --self-test | tee "$out/checks.txt"
# A separate executable exercises failures and queue limits. Neither its
# code nor its synthetic input data is copied into the distribution.
testapp="$out/EngineSmoke.app/Contents"
mkdir -p "$testapp/MacOS" "$testapp/Helpers"
cp Info.plist "$testapp/Info.plist"
plutil -replace CFBundleExecutable -string EngineSmoke "$testapp/Info.plist"
plutil -replace CFBundleIdentifier -string app.locallens.enginecheck "$testapp/Info.plist"
ditto "$app/Contents/Resources" "$testapp/Resources"
xcrun swiftc -swift-version 5 -parse-as-library Sources/MacEngine.swift Tests/EngineSmoke.swift -o "$testapp/MacOS/EngineSmoke"
"$testapp/MacOS/EngineSmoke" --missing-worker | tee "$out/missing-worker.txt"
cp "$node" "$testapp/Helpers/node"
"$testapp/MacOS/EngineSmoke" | tee "$out/engine-checks.txt"
mkdir "$out/LocalLens для Mac"
ditto "$app" "$out/LocalLens для Mac/LocalLens.app"
cp README-RU.txt "$out/LocalLens для Mac/Прочитайте перед запуском.txt"
ditto -c -k --sequesterRsrc --keepParent "$out/LocalLens для Mac" "$out/LocalLens-macOS-universal.zip"
mkdir "$out/extracted"
ditto -x -k "$out/LocalLens-macOS-universal.zip" "$out/extracted"
copy="$out/extracted/LocalLens для Mac/LocalLens.app"
codesign --verify --deep --strict "$copy"
"$copy/Contents/MacOS/LocalLens" --self-test | tee "$out/unpacked-checks.txt"
(cd "$out" && shasum -a 256 LocalLens-macOS-universal.zip > SHA256.txt)
echo "RESULT=$out"
