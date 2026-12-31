#!/bin/bash
# Local-only Chromium beta packager for the real Cercano desktop app.
#
# Adapts build-mac-app.sh (Cercano publish, alerts library, Info.plist) and
# desktop.nativecheck/cef/package.sh (CEF framework, helpers, notices, patched
# Avalonia interface check, ad hoc signing, bundle validation).
#
# Usage: build-chromium-beta.sh <extracted-cef-root> <patched-avalonia-dir>
#   <extracted-cef-root>    CEF tree already built by desktop.nativecheck/cef/build.sh
#                           (needs build/tests/cefsimple/Release/cefsimple.app and
#                           build/libcef_dll_wrapper/Release/libcef_dll_wrapper.a)
#   <patched-avalonia-dir>  directory containing libAvalonia.Native.OSX.dylib built
#                           with the AVNExtensionDropdownHandler rename (required)
#
# Ad hoc signing only: no identity, keychain or credentials are used. Output goes
# to a fresh temp directory and never replaces bin/Cercano.app. The runtime is the
# BLOCKED candidate in ../browser-build.json; this is not a release build.
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "usage: $0 <extracted-cef-root> <patched-avalonia-dir>" >&2
  exit 2
fi
[[ $(uname -s) == Darwin && $(uname -m) == arm64 ]] || { echo 'Apple Silicon Mac required' >&2; exit 1; }
# Refuse any signing identity configuration inherited from the CEF check.
if [[ ${CEF_CHECK_SIGN_ID+x} == x ]]; then
  echo 'CEF_CHECK_SIGN_ID is set; this packager is ad hoc only. Unset it.' >&2
  exit 1
fi

project=$(cd "$(dirname "$0")" && pwd)
cefcheck="$project/../desktop.nativecheck/cef"
root=$(cd "$1" && pwd)
patched_dir=$(cd "$2" && pwd)
rebuilt="$patched_dir/libAvalonia.Native.OSX.dylib"
beta_src="$cefcheck/beta.mm"
sample="$root/build/tests/cefsimple/Release/cefsimple.app/Contents"
wrapper="$root/build/libcef_dll_wrapper/Release/libcef_dll_wrapper.a"

for f in "$beta_src" "$rebuilt" "$wrapper" "$sample/Info.plist" "$root/include/cef_version.h" \
         "$root/CREDITS.html" "$root/LICENSE.txt" "$project/MacAlerts.m"; do
  [[ -f $f ]] || { echo "error: missing input: $f" >&2; exit 1; }
done
[[ -d "$sample/Frameworks" ]] || { echo "error: missing built helpers: $sample/Frameworks" >&2; exit 1; }

echo "NOTE: packaging BLOCKED CEF candidate $(plutil -extract blockedCandidate.cef raw -o - "$project/../browser-build.json"); local beta only." >&2

out=$(mktemp -d "${TMPDIR:-/tmp}/cercano-chromium-beta.XXXXXX")
# Keep the sample bundle and executable name so CEF resolves the matching
# "cefsimple Helper*.app" sandboxed helpers in Contents/Frameworks.
app="$out/cefsimple.app"
mac="$app/Contents/MacOS"
mkdir -p "$mac" "$app/Contents/Resources"
ditto "$sample/Frameworks" "$app/Contents/Frameworks"
cp "$root/CREDITS.html" "$root/LICENSE.txt" "$app/Contents/Resources/"

# Framework-dependent publish of the real app, as in build-mac-app.sh. Requires
# the existing osx-arm64 restore assets (obj/project.assets.json). Single-file
# bundles the managed DLLs and runtimeconfig into the apphost: loose DLLs in
# Contents/MacOS fail codesign. Native dylibs stay loose and are signed below.
dotnet publish "$project/Cercano.Desktop.csproj" -c Release -r osx-arm64 --self-contained false \
  --no-restore -p:CercanoChromiumBeta=true -p:PublishSingleFile=true -p:DebugType=None \
  -o "$mac" -v:q >&2
# The single-file apphost embeds Cercano.Desktop.dll, so renaming the host is safe.
mv "$mac/Cercano.Desktop" "$mac/cefsimple"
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
nm -arch arm64 -gUj "$stock" | sed 's/\$_ExtensionDropdownHandler$/$_AVNExtensionDropdownHandler/' | LC_ALL=C sort > "$out/expected"
nm -arch arm64 -gUj "$rebuilt" | LC_ALL=C sort > "$out/actual"
grep -Fxq '_OBJC_CLASS_$_AVNExtensionDropdownHandler' "$out/actual"
diff -u "$out/expected" "$out/actual"
lipo "$rebuilt" -verify_arch arm64
cp "$rebuilt" "$stock"
rm -f "$out/expected" "$out/actual"
echo "patched Avalonia sha256: $(shasum -a 256 "$rebuilt" | awk '{print $1}')" >&2

cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Cercano Chromium Beta</string>
  <key>CFBundleIdentifier</key><string>ai.cercano.desktop.chromiumbeta</string>
  <key>CFBundleExecutable</key><string>cefsimple</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleIconFile</key><string>Cercano.icns</string>
  <key>NSPrincipalClass</key><string>NSApplication</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
</dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist" >&2

# Ad hoc only: nested code first, then the containing app.
for item in "$mac"/*.dylib "$mac/desktop-launch" "$app"/Contents/Frameworks/*.framework "$app"/Contents/Frameworks/*.app; do
  codesign -s - --force "$item"
done
codesign -s - --force "$app"
codesign --verify --deep --strict "$app"

launcher="$out/launch-chromium-beta.sh"
cat > "$launcher" <<'LAUNCH'
#!/bin/bash
# Launch the local Cercano Chromium beta only after explicit warning acceptance.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
exe="$here/cefsimple.app/Contents/MacOS/cefsimple"
[[ -x $exe ]] || { echo "missing beta app: $exe" >&2; exit 1; }
cat >&2 <<'WARN'
WARNING: Cercano Chromium beta (local, unsupported)
- Embeds a BLOCKED CEF/Chromium candidate whose security-fix coverage is unverified.
- Uses a locally patched Avalonia native library and ad hoc signatures.
- Not reviewed for release; do not browse untrusted or sensitive sites.
WARN
[[ -t 0 ]] || { echo 'Refusing: acceptance must be typed interactively.' >&2; exit 1; }
read -r -p 'Type "i accept the risk" (any capitalization) to continue: ' answer
shopt -s nocasematch
[[ $answer == 'i accept the risk' ]] || { echo 'Not accepted; not launching.' >&2; exit 1; }
shopt -u nocasematch
export CERCANO_CHROMIUM_BETA=1
if [[ ${1:-} == --browser-check ]]; then
    export CERCANO_DISABLE_CREDENTIALS=1
    echo 'Browser check: local test chat only. Click Example Domain in the transcript.' >&2
elif [[ $# -eq 0 ]] || [[ $# -eq 1 && $1 == --daylight ]]; then
    # Match cercano_d: prefer the published host, never override explicit targets.
    state_dir="${CERCANO_DEVELOPMENT_STATE:-${XDG_CONFIG_HOME:-$HOME/.config}/cercano}"
    if [[ -f "$state_dir/current-target.json" ]]; then
        set -- "$@" --dev-host
    fi
fi
exec "$exe" "$@"
LAUNCH
chmod +x "$launcher"
bash -n "$launcher"

python3 -I "$project/verify-chromium-beta.py" "$app" "$root" "$rebuilt"
python3 -I "$cefcheck/class_check.py" "$app"
echo "$launcher"
