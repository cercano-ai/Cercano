#!/bin/sh
# Build a local, unsigned, framework-dependent app. Requires the .NET 10 runtime.
# Publishes to the stable path bin/Cercano.app (replacing any previous build)
# and prints it; the scratch staging directory is removed afterwards.
#
# On Apple Silicon, when the local internal Chromium build is present at
# $HOME/Library/Application Support/Cercano/ChromiumBeta/156.0.35, the app is
# built with the embedded Chromium engine by default (build-chromium-beta.sh,
# ad hoc signed, local only). Otherwise the app is built without an engine. If
# the previous app embeds Chromium but the inputs are missing, the build fails
# rather than silently replacing it with an engine-less app.
set -eu
project=$(dirname "$0")
stable="$project/bin/Cercano.app"
chromium_root="$HOME/Library/Application Support/Cercano/ChromiumBeta/156.0.35"
case $(uname -m) in
  arm64) rid=osx-arm64 ;;
  x86_64) rid=osx-x64 ;;
  *) echo 'Unsupported Mac architecture' >&2; exit 1 ;;
esac
chromium=no
if [ "$rid" = osx-arm64 ] && [ -d "$chromium_root" ]; then
  chromium=yes
elif [ -e "$stable/Contents/Frameworks/Chromium Embedded Framework.framework" ] ||
     [ -e "$stable/Contents/MacOS/libCercanoChromium.dylib" ]; then
  echo "error: $stable embeds Chromium but the local Chromium build is missing:" >&2
  echo "  $chromium_root (Apple Silicon required); not replacing it" >&2
  exit 1
fi
mkdir -p "$project/bin"
stage=$(mktemp -d "$project/bin/mac.XXXXXX")
trap 'rm -rf "$stage"' EXIT
app="$stage/Cercano.app"
if [ "$chromium" = yes ]; then
  echo "Building with local Chromium: $chromium_root" >&2
  bash "$project/build-chromium-beta.sh" "$chromium_root" "$chromium_root" "$app" >&2
else
  dotnet publish "$project/Cercano.Desktop.csproj" -r "$rid" --self-contained false -o "$app/Contents/MacOS" -v:q >&2
  xcrun --sdk macosx clang -fobjc-arc -dynamiclib \
    -framework Foundation -framework UserNotifications \
    "$project/MacAlerts.m" -o "$app/Contents/MacOS/libCercanoAlerts.dylib" >&2
  mkdir -p "$app/Contents/Resources"
  mv "$app/Contents/MacOS/Icons/Cercano.icns" "$app/Contents/Resources/"
  cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Cercano</string>
  <key>CFBundleIdentifier</key><string>ai.cercano.desktop</string>
  <key>CFBundleExecutable</key><string>Cercano.Desktop</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleIconFile</key><string>Cercano.icns</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
  plutil -lint "$app/Contents/Info.plist" >&2
fi
# Publish the finished build to the stable path the launcher resolves. The
# staging directory moves into place as one unit, so readers never see a
# half-built app; a previous build is replaced only after staging succeeds.
previous="$stable.previous"
rm -rf "$previous"
if [ -d "$stable" ]; then mv "$stable" "$previous"; fi
mv "$app" "$stable"
rm -rf "$stage" "$previous"
printf '%s\n' "$stable"
