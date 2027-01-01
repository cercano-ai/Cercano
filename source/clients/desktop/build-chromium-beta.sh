#!/bin/bash
# Local-only Chromium beta staging builder for the real Cercano desktop app.
#
# Called by build-mac-app.sh on Apple Silicon when the local internal Chromium
# build is present. Adapts desktop.nativecheck/cef/package.sh (CEF framework,
# helpers, notices, patched Avalonia interface check, development signing, bundle
# validation) into the standard Cercano bundle.
#
# Usage: build-chromium-beta.sh <extracted-cef-root> <patched-avalonia-dir> <destination-app>
#   <extracted-cef-root>    CEF tree already built by desktop.nativecheck/cef/build.sh
#                           (needs build/tests/cefsimple/Release/cefsimple.app and
#                           build/libcef_dll_wrapper/Release/libcef_dll_wrapper.a)
#   <patched-avalonia-dir>  directory containing libAvalonia.Native.OSX.dylib built
#                           with the AVNExtensionDropdownHandler rename (required)
#   <destination-app>       staging path to create, named Cercano.app; must not
#                           exist. The caller publishes it to the stable path.
#
# Writes nothing to stdout (diagnostics go to stderr), so the caller's stdout
# contract is unchanged. Sign the app with the terminal development identity.
# It never replaces an existing app: the caller does that
# only after this script succeeds. The runtime is the BLOCKED candidate in
# ../browser-build.json; this is not a release build.
set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "usage: $0 <extracted-cef-root> <patched-avalonia-dir> <destination-app>" >&2
  exit 2
fi
[[ $(uname -s) == Darwin && $(uname -m) == arm64 ]] || { echo 'Apple Silicon Mac required' >&2; exit 1; }
# Refuse any signing identity configuration inherited from the CEF check.
if [[ ${CEF_CHECK_SIGN_ID+x} == x ]]; then
  echo 'CEF_CHECK_SIGN_ID is set; unset it for desktop builds.' >&2
  exit 1
fi

project=$(cd "$(dirname "$0")" && pwd)
cefcheck="$project/../desktop.nativecheck/cef"
root=$(cd "$1" && pwd)
patched_dir=$(cd "$2" && pwd)
[[ $(basename "$3") == Cercano.app ]] || { echo "error: destination must be named Cercano.app: $3" >&2; exit 1; }
app="$(cd "$(dirname "$3")" && pwd)/Cercano.app"
[[ ! -e $app ]] || { echo "error: destination already exists: $app" >&2; exit 1; }
rebuilt="$patched_dir/libAvalonia.Native.OSX.dylib"
beta_src="$cefcheck/beta.mm"
sample="$root/build/tests/cefsimple/Release/cefsimple.app/Contents"
wrapper="$root/build/libcef_dll_wrapper/Release/libcef_dll_wrapper.a"

for f in "$beta_src" "$rebuilt" "$wrapper" "$sample/Info.plist" "$root/include/cef_version.h" \
         "$root/CREDITS.html" "$root/LICENSE.txt" "$project/MacAlerts.m" \
         "$project/verify-chromium-beta.py" "$cefcheck/class_check.py"; do
  [[ -f $f ]] || { echo "error: missing input: $f" >&2; exit 1; }
done
[[ -d "$sample/Frameworks" ]] || { echo "error: missing built helpers: $sample/Frameworks" >&2; exit 1; }

echo "NOTE: packaging BLOCKED CEF candidate $(plutil -extract blockedCandidate.cef raw -o - "$project/../browser-build.json"); local beta only." >&2

work=$(mktemp -d "${TMPDIR:-/tmp}/cercano-chromium-beta.XXXXXX")
trap 'rm -rf "$work"' EXIT

# Standard Cercano bundle: executable Cercano.Desktop, so the sandboxed helpers
# are renamed to the matching "Cercano.Desktop Helper*.app" below.
exe_name=Cercano.Desktop
mac="$app/Contents/MacOS"
frameworks="$app/Contents/Frameworks"
mkdir -p "$mac" "$app/Contents/Resources"
ditto "$sample/Frameworks" "$frameworks"
cp "$root/CREDITS.html" "$root/LICENSE.txt" "$app/Contents/Resources/"

# Rename each sandboxed helper app and executable, and update its plist.
renamed=0
for src in "$frameworks"/cefsimple\ Helper*.app; do
  [[ -d $src ]] || { echo "error: missing helper apps in $frameworks" >&2; exit 1; }
  old=$(basename "$src" .app)
  new="$exe_name${old#cefsimple}"
  dst="$frameworks/$new.app"
  [[ ! -e $dst ]] || { echo "error: helper already exists: $dst" >&2; exit 1; }
  plist="$src/Contents/Info.plist"
  [[ -f "$src/Contents/MacOS/$old" ]] || { echo "error: missing helper executable: $old" >&2; exit 1; }
  [[ $(plutil -extract CFBundleExecutable raw -o - "$plist") == "$old" ]] ||
    { echo "error: unexpected helper executable in $plist" >&2; exit 1; }
  id=$(plutil -extract CFBundleIdentifier raw -o - "$plist")
  [[ $id == org.cef.cefsimple.helper* ]] || { echo "error: unexpected helper identifier: $id" >&2; exit 1; }
  mv "$src" "$dst"
  mv "$dst/Contents/MacOS/$old" "$dst/Contents/MacOS/$new"
  plist="$dst/Contents/Info.plist"
  plutil -replace CFBundleExecutable -string "$new" "$plist"
  plutil -replace CFBundleName -string "$new" "$plist"
  plutil -replace CFBundleDisplayName -string "$new" "$plist"
  plutil -replace CFBundleIdentifier -string "ai.cercano.desktop.${id#org.cef.cefsimple.}" "$plist"
  plutil -lint "$plist" >&2
  renamed=$((renamed + 1))
done
[[ $renamed -eq 5 ]] || { echo "error: expected 5 helper apps, renamed $renamed" >&2; exit 1; }

# Framework-dependent publish of the real app, as in build-mac-app.sh. Restores
# the packages required for osx-arm64. Single-file bundles the managed DLLs and
# runtimeconfig into the apphost: loose DLLs in Contents/MacOS fail codesign.
# Native dylibs stay loose and are signed below.
dotnet publish "$project/Cercano.Desktop.csproj" -c Release -r osx-arm64 --self-contained false \
  -p:CercanoChromiumBeta=true -p:PublishSingleFile=true -p:DebugType=None \
  -o "$mac" -v:q >&2
[[ -f "$mac/$exe_name" ]] || { echo "error: publish did not produce $mac/$exe_name" >&2; exit 1; }
mv "$mac/Icons/Cercano.icns" "$app/Contents/Resources/"
# Remaining icons (e.g. Cercano.png) are data, not code; codesign rejects them
# in Contents/MacOS, so move the whole directory into Resources.
mv "$mac/Icons" "$app/Contents/Resources/Icons"

xcrun --sdk macosx clang -arch arm64 -fobjc-arc -dynamiclib \
  -framework Foundation -framework UserNotifications \
  "$project/MacAlerts.m" -o "$mac/libCercanoAlerts.dylib" >&2
xcrun --sdk macosx clang++ -arch arm64 -std=c++20 -dynamiclib -fobjc-arc -framework Cocoa \
  -I"$root" "$beta_src" "$wrapper" -o "$mac/libCercanoChromium.dylib" >&2

# Required patched Avalonia: check its exported interface against the stock
# package library before replacing it (same rule as package.sh).
stock="$mac/libAvaloniaNative.dylib"
[[ -f $stock ]] || { echo "error: publish did not produce $stock" >&2; exit 1; }
nm -arch arm64 -gUj "$stock" | sed 's/\$_ExtensionDropdownHandler$/$_AVNExtensionDropdownHandler/' | LC_ALL=C sort > "$work/expected"
nm -arch arm64 -gUj "$rebuilt" | LC_ALL=C sort > "$work/actual"
grep -Fxq '_OBJC_CLASS_$_AVNExtensionDropdownHandler' "$work/actual"
diff -u "$work/expected" "$work/actual" >&2
lipo "$rebuilt" -verify_arch arm64
cp "$rebuilt" "$stock"
echo "patched Avalonia sha256: $(shasum -a 256 "$rebuilt" | awk '{print $1}')" >&2

cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Cercano</string>
  <key>CFBundleIdentifier</key><string>ai.cercano.desktop</string>
  <key>CFBundleExecutable</key><string>Cercano.Desktop</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleIconFile</key><string>Cercano.icns</string>
  <key>NSPrincipalClass</key><string>NSApplication</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
</dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist" >&2

# The desktop process owns the Keychain item. Keep the internal helpers and
# libraries ad hoc; the package verifier checks the patched library byte for byte.
signer="$project/../../server/scripts/codesign-if-available.sh"
identity=$(bash "$signer" --resolve-identity | sed -n '1p')
if [[ -z $identity ]]; then
  echo 'No development identity selected; using ad hoc desktop signing.' >&2
  identity=-
fi
for item in "$mac"/*.dylib "$mac/desktop-launch" "$frameworks"/*.framework "$frameworks"/*.app; do
  codesign -s - --force "$item" >&2
done
# A signing failure must stop the build, not silently change the app identity.
codesign --force --timestamp=none --sign "$identity" --identifier ai.cercano.desktop "$app" >&2
codesign --verify --deep --strict "$app" >&2

CERCANO_DESKTOP_EXPECTED_SIGNER="$identity" python3 -I "$project/verify-chromium-beta.py" "$app" "$root" "$rebuilt" >&2
python3 -I "$cefcheck/class_check.py" "$app" >&2
