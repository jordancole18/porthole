#!/bin/bash
# Builds Porthole.app and its disk image, on a Mac: packaging/mac/build.sh <arm64|x64> <version> <output.dmg>
set -euo pipefail
cd "$(dirname "$0")/../.."
arch=$1 version=$2 dmg=$3
work=$(mktemp -d)
app="$work/image/Porthole.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$work/Porthole.iconset"

dotnet publish mac/Porthole.Mac.csproj -c Release -r "osx-$arch" --self-contained true -p:Version="$version" -p:DebugType=none -o "$app/Contents/MacOS"
sed "s/VERSION/$version/" packaging/mac/Info.plist > "$app/Contents/Info.plist"
swift packaging/mac/art.swift "$work"
iconutil -c icns "$work/Porthole.iconset" -o "$app/Contents/Resources/Porthole.icns"

# Signed only "ad hoc", which Apple's chips need to run it at all. It says nothing about who made it.
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"

command -v create-dmg > /dev/null || brew install create-dmg
tiffutil -cathidpicheck "$work/background.png" "$work/background@2x.png" -out "$work/background.tiff"
rm -f "$dmg"
create-dmg --volname Porthole --volicon "$app/Contents/Resources/Porthole.icns" --background "$work/background.tiff" \
  --window-size 600 400 --icon-size 112 --icon Porthole.app 150 170 --hide-extension Porthole.app --app-drop-link 450 170 \
  --no-internet-enable "$dmg" "$work/image"
rm -rf "$work"
