#!/bin/bash
# Builds DiscordRoute.app for macOS into artifacts/mac/<arch>/ and zips it:
#   Contents/MacOS/DiscordRoute    SwiftUI menu bar app (mac/DiscordRouteMenu)
#   Contents/MacOS/discordrouted   .NET daemon, one self-contained file (src/DiscordRoute.Mac.Daemon)
# The bundle is ad-hoc signed (no Developer ID yet), so Gatekeeper asks once: see docs/MACOS.md.
# The daemon is not compressed inside its single file: compressed assemblies are unpacked into memory
# (measured: 84 MB peak instead of 61 MB); the zip compresses it anyway.
# Usage: scripts/build-mac.sh [arm64|x64] [version]   (defaults: this Mac, version from Directory.Build.props)
# Needs the .NET 10 SDK and Swift (the Xcode Command Line Tools are enough).
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ARCH="${1:-$(uname -m)}"
[ "$ARCH" = x86_64 ] && ARCH=x64
case "$ARCH" in
  arm64) SWIFT_ARCH=arm64 ;;
  x64) SWIFT_ARCH=x86_64 ;;
  *) echo "architecture must be arm64 or x64"; exit 2 ;;
esac
VERSION="${2:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props")}"
OUT="$ROOT/artifacts/mac/$ARCH"
APP="$OUT/DiscordRoute.app"
MENU="$ROOT/mac/DiscordRouteMenu"

rm -rf "$OUT"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

echo "== daemon: osx-$ARCH, version $VERSION"
dotnet publish "$ROOT/src/DiscordRoute.Mac.Daemon" -c Release -r "osx-$ARCH" --self-contained \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=none -p:Version="$VERSION" -o "$OUT/daemon" --nologo -v quiet
cp "$OUT/daemon/discordrouted" "$APP/Contents/MacOS/discordrouted"

echo "== menu bar app: $SWIFT_ARCH"
swift build -c release --arch "$SWIFT_ARCH" --package-path "$MENU" > /dev/null
cp "$(swift build -c release --arch "$SWIFT_ARCH" --package-path "$MENU" --show-bin-path)/DiscordRoute" "$APP/Contents/MacOS/DiscordRoute"

echo "== icon"
HOST_BIN="$APP/Contents/MacOS/DiscordRoute"
if [ "$SWIFT_ARCH" != "$(uname -m)" ]; then   # cross build: render the icon with a build for this Mac
  swift build -c release --package-path "$MENU" > /dev/null
  HOST_BIN="$(swift build -c release --package-path "$MENU" --show-bin-path)/DiscordRoute"
fi
"$HOST_BIN" --write-icons "$OUT/AppIcon.iconset"
iconutil -c icns "$OUT/AppIcon.iconset" -o "$APP/Contents/Resources/AppIcon.icns"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>io.github.furkankocatas.discordroute</string>
  <key>CFBundleName</key><string>DiscordRoute</string>
  <key>CFBundleDisplayName</key><string>DiscordRoute</string>
  <key>CFBundleExecutable</key><string>DiscordRoute</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>LSUIElement</key><true/>
  <key>NSHumanReadableCopyright</key><string>MIT License</string>
</dict>
</plist>
PLIST

echo "== sign (ad-hoc) and zip"
codesign --force --sign - "$APP/Contents/MacOS/discordrouted"
codesign --force --sign - "$APP"
codesign --verify --deep --strict "$APP"
ZIP="$ROOT/artifacts/mac/DiscordRoute-macOS-$ARCH.zip"
rm -f "$ZIP"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$ZIP"
du -sh "$APP" "$ZIP"
shasum -a 256 "$ZIP"
