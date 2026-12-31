#!/bin/bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$1" && pwd)
out=$(mktemp -d)
# Keep the sample bundle name so CEF locates the matching signed helper apps.
app="$out/cefsimple.app"
mac="$app/Contents/MacOS"
mkdir -p "$mac"
sample="$root/build/tests/cefsimple/Release/cefsimple.app/Contents"
ditto "$sample/Frameworks" "$app/Contents/Frameworks"
cp "$sample/Info.plist" "$app/Contents/Info.plist"
# Ship the upstream notices unchanged alongside the runtime; added before signing.
mkdir -p "$app/Contents/Resources"
cp "$root/CREDITS.html" "$root/LICENSE.txt" "$app/Contents/Resources/"
dotnet publish "$here/../../desktop.cefcheck/Probe.csproj" -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -o "$mac"
mv "$mac/Probe" "$mac/cefsimple"
clang++ -std=c++20 -dynamiclib -fobjc-arc -framework Cocoa -I"$root" "$here/probe.mm" \
  "$root/build/libcef_dll_wrapper/Release/libcef_dll_wrapper.a" -o "$mac/libprobe.dylib"
for item in "$mac"/*.dylib "$app"/Contents/Frameworks/*.framework "$app"/Contents/Frameworks/*.app "$app"; do
  codesign -s - --force "$item"
done
codesign --verify --deep --strict "$app"
python3 "$here/verify_bundle.py" "$app" "$root"
echo "$mac/cefsimple"
