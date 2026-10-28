#!/usr/bin/env bash
# Publishes the Avalonia app and builds "PostFree.app" plus a .dmg.
#   packaging/macos/build-app.sh [version] [osx-arm64|osx-x64]
# Output: artifacts/macos/PostFree-<version>-<rid>.dmg
# Signing and notarization run only when their env vars are set:
#   SIGN_IDENTITY="Developer ID Application: ..."  (codesign)
#   NOTARY_PROFILE=<keychain profile from `xcrun notarytool store-credentials`>
# NOTE: untested on macOS/Linux. No entitlements file yet; add one (allow-jit etc.) if the hardened runtime rejects the app.
set -euo pipefail
version="${1:-1.0.0}"
rid="${2:-osx-arm64}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="$root/artifacts/macos"
app="$out/PostFree.app"
publish="$out/publish-$rid"

rm -rf "$publish" "$app"
dotnet publish "$root/src/PostFree.Avalonia/PostFree.Avalonia.csproj" -c Release -r "$rid" --self-contained \
  -p:Version="$version" -p:SatelliteResourceLanguages=en -o "$publish"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$publish/." "$app/Contents/MacOS/"

# .icns from the rendered PNGs (no 16 px source; iconutil accepts a partial set).
iconset="$out/PostFree.iconset"
rm -rf "$iconset" && mkdir -p "$iconset"
png="$root/art/png/postfree"
cp "$png-32.png" "$iconset/icon_16x16@2x.png"
cp "$png-32.png" "$iconset/icon_32x32.png"
cp "$png-64.png" "$iconset/icon_32x32@2x.png"
cp "$png-128.png" "$iconset/icon_128x128.png"
cp "$png-256.png" "$iconset/icon_128x128@2x.png"
cp "$png-256.png" "$iconset/icon_256x256.png"
cp "$png-512.png" "$iconset/icon_256x256@2x.png"
cp "$png-512.png" "$iconset/icon_512x512.png"
cp "$png-1024.png" "$iconset/icon_512x512@2x.png"
iconutil -c icns "$iconset" -o "$app/Contents/Resources/PostFree.icns"

cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>PostFree</string>
  <key>CFBundleDisplayName</key><string>PostFree</string>
  <key>CFBundleIdentifier</key><string>app.postfree</string>
  <key>CFBundleExecutable</key><string>PostFree</string>
  <key>CFBundleIconFile</key><string>PostFree.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>Copyright (c) 2026 Almesalati. MIT License.</string>
</dict>
</plist>
EOF

if [[ -n "${SIGN_IDENTITY:-}" ]]; then
  codesign --force --deep --options runtime --timestamp --sign "$SIGN_IDENTITY" "$app"
else
  # Ad-hoc: Apple Silicon reports a downloaded bundle without any signature as "damaged"; with one, right-click > Open works.
  codesign --force --deep --sign - "$app"
fi

dmg="$out/PostFree-$version-$rid.dmg"
rm -f "$dmg"
hdiutil create -volname "PostFree" -srcfolder "$app" -ov -format UDZO "$dmg"

if [[ -n "${SIGN_IDENTITY:-}" && -n "${NOTARY_PROFILE:-}" ]]; then
  codesign --sign "$SIGN_IDENTITY" --timestamp "$dmg"
  xcrun notarytool submit "$dmg" --keychain-profile "$NOTARY_PROFILE" --wait
  xcrun stapler staple "$dmg"
fi
echo "$dmg"
