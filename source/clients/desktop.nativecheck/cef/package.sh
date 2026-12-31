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
# Optional source-built Avalonia for this isolated probe only. Check the
# exported interface against the package before replacing the staging copy.
if [[ -n ${2:-} ]]; then
  stock="$mac/libAvaloniaNative.dylib"
  rebuilt="$2/libAvalonia.Native.OSX.dylib"
  nm -arch arm64 -gUj "$stock" | sed 's/\$_ExtensionDropdownHandler$/$_AVNExtensionDropdownHandler/' | LC_ALL=C sort > "$out/expected"
  nm -arch arm64 -gUj "$rebuilt" | LC_ALL=C sort > "$out/actual"
  grep -Fxq '_OBJC_CLASS_$_AVNExtensionDropdownHandler' "$out/actual"
  diff -u "$out/expected" "$out/actual"
  lipo "$rebuilt" -verify_arch arm64
  cp "$rebuilt" "$stock"
fi
for item in "$mac"/*.dylib "$app"/Contents/Frameworks/*.framework "$app"/Contents/Frameworks/*.app "$app"; do
  codesign -s - --force "$item"
done
codesign --verify --deep --strict "$app"
python3 "$here/verify_bundle.py" "$app" "$root"
if [[ -n ${2:-} ]]; then
  python3 -I "$here/class_check.py" "$app"
fi
echo "$mac/cefsimple"
