#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT="$(pwd)"

echo "==> Publishing engine"
./scripts/build-engine.sh

echo "==> Generating Xcode project"
( cd app && xcodegen generate )

echo "==> Building app"
DERIVED="$ROOT/app/build"
xcodebuild -project app/dnSpy.xcodeproj -scheme dnSpy -configuration Release \
  -destination 'platform=macOS' -derivedDataPath "$DERIVED" \
  CODE_SIGN_IDENTITY="-" CODE_SIGNING_REQUIRED=NO clean build

APP="$DERIVED/Build/Products/Release/dnSpy.app"
echo "==> Embedding engine into app bundle"
RES="$APP/Contents/Resources/engine"
rm -rf "$RES"; mkdir -p "$RES"
cp -R engine/publish/. "$RES/"

echo "==> Ad-hoc signing"
codesign --force --deep --sign - "$APP"

echo "==> Staging dist/"
rm -rf dist; mkdir -p dist
cp -R "$APP" dist/
echo "built → dist/dnSpy.app"
