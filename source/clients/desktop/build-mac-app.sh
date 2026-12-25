#!/bin/sh
# Build a local, unsigned, framework-dependent app. Requires the .NET 10 runtime.
# Publishes to the stable path bin/Cercano.app (replacing any previous build)
# and prints it; the scratch staging directory is removed afterwards.
set -eu
project=$(dirname "$0")
mkdir -p "$project/bin"
stage=$(mktemp -d "$project/bin/mac.XXXXXX")
app="$stage/Cercano.app"
stable="$project/bin/Cercano.app"
case $(uname -m) in
  arm64) rid=osx-arm64 ;;
  x86_64) rid=osx-x64 ;;
  *) echo 'Unsupported Mac architecture' >&2; exit 1 ;;
esac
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
# Publish the finished build to the stable path the launcher resolves. The
# staging directory moves into place as one unit, so readers never see a
# half-built app; a previous build is replaced only after staging succeeds.
previous="$stable.previous"
rm -rf "$previous"
if [ -d "$stable" ]; then mv "$stable" "$previous"; fi
mv "$app" "$stable"
rm -rf "$stage" "$previous"
printf '%s\n' "$stable"
