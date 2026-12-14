#!/bin/zsh
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT_DIR"

echo "================================================================="
echo "  KanoAyu Partition Magic for Mac - Release Build & Packaging"
echo "================================================================="

APP_VERSION="1.0.2"
APP_NAME="KanoAyu Partition Magic.app"

echo ">>> [1/5] Generating Xcode project & running XCTest suite..."
xcodegen generate >/dev/null
xcodebuild test \
    -project KanoAyuPartitionMagic.xcodeproj \
    -scheme KanoAyuPartitionMagic \
    -destination 'platform=macOS' \
    >/dev/null

echo "✓ XCTest suite passed"

echo ">>> [2/5] Building Universal Binary (arm64 + x86_64) Release..."
rm -rf "$ROOT_DIR/build" "$ROOT_DIR/Release"
mkdir -p "$ROOT_DIR/Release" "$ROOT_DIR/Distribution"

xcodebuild \
    -project KanoAyuPartitionMagic.xcodeproj \
    -scheme KanoAyuPartitionMagic \
    -configuration Release \
    ARCHS="arm64 x86_64" \
    ONLY_ACTIVE_ARCH=NO \
    -derivedDataPath "$ROOT_DIR/build" \
    build >/dev/null

BUILT_APP="$ROOT_DIR/build/Build/Products/Release/$APP_NAME"
RELEASE_APP="$ROOT_DIR/Release/$APP_NAME"
ditto "$BUILT_APP" "$RELEASE_APP"

echo ">>> [3/5] Verifying Universal Binary, Code Signature, and String Hygiene..."
lipo -info "$RELEASE_APP/Contents/MacOS/KanoAyuPartitionMagic"
codesign -s - --force --deep --identifier com.kanoayu.partitionmagic "$RELEASE_APP"
codesign --verify --deep --strict "$RELEASE_APP"

python3 - "$RELEASE_APP/Contents/MacOS/KanoAyuPartitionMagic" "$ROOT_DIR" << 'PYEOF'
import os, sys

bin_path = sys.argv[1]
root_dir = sys.argv[2]
forbidden = ['\u548c\u6cc9\u5983\u611b', '\u3072\u3088\u308a\u3093', '\u304a\u5144']

data = open(bin_path, 'rb').read()
for word in forbidden:
    if word.encode('utf-8') in data or word.encode('utf-16le') in data:
        print(f'ERROR: forbidden string in binary: {word}')
        sys.exit(1)

for dirpath, dirnames, filenames in os.walk(root_dir):
    dirnames[:] = [d for d in dirnames if d not in ('.git', 'build', 'Release', 'Distribution', '.build')]
    for fn in filenames:
        if fn.endswith(('.swift', '.md', '.txt', '.json', '.yml', '.sh')):
            p = os.path.join(dirpath, fn)
            txt = open(p, 'r', encoding='utf-8', errors='ignore').read()
            for word in forbidden:
                if word in txt:
                    print(f'ERROR: forbidden string {word} in {p}')
                    sys.exit(1)

print('✓ Public binary & source hygiene check OK (0 forbidden strings)')
PYEOF

echo ">>> [4/5] Creating Distribution DMG..."
STAGE_DMG="$(mktemp -d)"
trap 'rm -rf "$STAGE_DMG"' EXIT

ditto "$RELEASE_APP" "$STAGE_DMG/$APP_NAME"
ln -s /Applications "$STAGE_DMG/Applications"
cp "$ROOT_DIR/Readme.txt" "$STAGE_DMG/Readme.txt"
cp "$ROOT_DIR/LICENSE" "$STAGE_DMG/LICENSE.txt"

DMG_NAME="KanoAyuPartitionMagic_v${APP_VERSION}.dmg"
DMG_PATH="$ROOT_DIR/Distribution/$DMG_NAME"
rm -f "$ROOT_DIR"/Distribution/*.dmg "$ROOT_DIR"/Distribution/*.zip

hdiutil create \
    -volname "KanoAyu Partition Magic v${APP_VERSION}" \
    -srcfolder "$STAGE_DMG" \
    -ov \
    -format UDZO \
    "$DMG_PATH" >/dev/null

hdiutil verify "$DMG_PATH"

echo ">>> [5/5] Creating Blog Distribution ZIP Archive..."
STAGE_ZIP="$(mktemp -d)"
PKG_DIR="$STAGE_ZIP/KanoAyuPartitionMagic_v${APP_VERSION}_Distribution"
mkdir -p "$PKG_DIR"

cp "$DMG_PATH" "$PKG_DIR/$DMG_NAME"
cp "$ROOT_DIR/Readme.txt" "$PKG_DIR/Readme.txt"
cp "$ROOT_DIR/LICENSE" "$PKG_DIR/LICENSE.txt"
cp "$ROOT_DIR/プロジェクト概要.md" "$PKG_DIR/プロジェクト概要.md"
cp "$ROOT_DIR/仕様書.md" "$PKG_DIR/仕様書.md"
cp "$ROOT_DIR/要件定義書.md" "$PKG_DIR/要件定義書.md"
(cd "$PKG_DIR" && shasum -a 256 "$DMG_NAME" > SHA256SUMS.txt)

ZIP_NAME="KanoAyuPartitionMagic_v${APP_VERSION}_Distribution.zip"
ZIP_PATH="$ROOT_DIR/Distribution/$ZIP_NAME"
rm -f "$ZIP_PATH"

(cd "$STAGE_ZIP" && ditto -c -k --sequesterRsrc "KanoAyuPartitionMagic_v${APP_VERSION}_Distribution" "$ZIP_PATH")
rm -rf "$STAGE_ZIP"

echo ""
echo "================================================================="
echo "  Build & Distribution Packaging Complete!"
echo "================================================================="
ls -lh "$ROOT_DIR/Distribution"
