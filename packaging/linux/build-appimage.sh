#!/usr/bin/env bash
# Publishes the Avalonia app (linux-x64) and builds an AppImage plus a tarball.
#   packaging/linux/build-appimage.sh [version]
# Output: artifacts/linux/PostFree-<version>-x86_64.AppImage and PostFree-<version>-linux-x64.tar.gz
# Needs appimagetool on PATH (or APPIMAGETOOL=/path/to/appimagetool); without it only the tarball is built.
# APPIMAGE_RUNTIME=/path/to/runtime-x86_64 uses that AppImage runtime instead of letting appimagetool download one.
# NOTE: untested on macOS/Linux.
set -euo pipefail
version="${1:-1.0.0}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="$root/artifacts/linux"
appdir="$out/PostFree.AppDir"
name="PostFree-$version"

rm -rf "$appdir" && mkdir -p "$appdir/usr/bin" "$out"
dotnet publish "$root/src/PostFree.Avalonia/PostFree.Avalonia.csproj" -c Release -r linux-x64 --self-contained \
  -p:Version="$version" -p:SatelliteResourceLanguages=en -o "$appdir/usr/bin"

cat > "$appdir/postfree.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=PostFree
Comment=API client
Exec=PostFree %U
Icon=postfree
Categories=Development;Network;
Terminal=false
EOF
for size in 32 64 128 256 512 1024; do
  dir="$appdir/usr/share/icons/hicolor/${size}x${size}/apps"
  mkdir -p "$dir" && cp "$root/art/png/postfree-$size.png" "$dir/postfree.png"
done
mkdir -p "$appdir/usr/share/applications" && cp "$appdir/postfree.desktop" "$appdir/usr/share/applications/"
cp "$root/art/png/postfree-256.png" "$appdir/postfree.png"
printf '#!/bin/sh\nexec "$(dirname "$(readlink -f "$0")")/usr/bin/PostFree" "$@"\n' > "$appdir/AppRun"
chmod +x "$appdir/AppRun" "$appdir/usr/bin/PostFree"

# Tarball: the same tree (bin, .desktop, icons); unpack anywhere and run AppRun or usr/bin/PostFree.
tar -czf "$out/$name-linux-x64.tar.gz" -C "$out" --transform "s,^PostFree.AppDir,$name," PostFree.AppDir

tool="${APPIMAGETOOL:-$(command -v appimagetool || true)}"
if [[ -n "$tool" ]]; then
  ARCH=x86_64 "$tool" ${APPIMAGE_RUNTIME:+--runtime-file "$APPIMAGE_RUNTIME"} "$appdir" "$out/$name-x86_64.AppImage"
else
  echo "appimagetool not found: skipped the AppImage" >&2
fi
