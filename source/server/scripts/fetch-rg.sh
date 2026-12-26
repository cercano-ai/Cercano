#!/bin/bash
# Vendor a pinned ripgrep beside the Cercano binaries (default: bin/rg).
#
# The Grep capability prefers ripgrep; this script makes `make build`
# self-sufficient on dev machines so no user installs anything. The
# Grep tool finds the result via its executable-directory lookup
# (internal/capabilities/builtins grep.go: rgExecutable).
#
# Digests are ripgrep's OWN release .sha256 assets for v16.0.0,
# retrieved 2026-12-23; the darwin-arm64 archive was additionally
# downloaded and re-hashed locally to confirm. Pinned here so a
# replaced upstream asset cannot silently change executable tooling.
#
# Usage: scripts/fetch-rg.sh [DEST_DIR]   (default: bin)
# Exit 0: rg ready (or already cached at the pinned version).
# Exit 1: download/checksum/extract failure.
# Exit 2: usage error.
# Exit 3: platform unsupported (caller treats as warning — Grep falls
#         back to POSIX grep).
#
# Cached fast path: an existing rg reporting the pinned version is
# left untouched, so repeat builds do not need the network. An
# offline machine keeps its previously vendored rg.
set -euo pipefail

RG_VERSION="16.0.0"
DEST="${1:-bin}"
[ $# -le 1 ] || { echo "usage: $0 [DEST_DIR]" >&2; exit 2; }

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"

# GOOS/GOARCH may be set for cross builds; default to the host.
GOOS="${GOOS:-$(uname -s)}"
GOARCH="${GOARCH:-$(uname -m)}"
case "$GOOS" in
  Darwin) os=darwin ;;
  Linux) os=linux ;;
  MINGW*|MSYS*|CYGWIN*|windows) os=windows ;;
  *) os="$GOOS" ;;
esac
case "$GOARCH" in
  arm64|aarch64) arch=arm64 ;;
  x86_64|amd64) arch=amd64 ;;
  *) arch="$GOARCH" ;;
esac

case "$os-$arch" in
  darwin-arm64)
    triplet="aarch64-apple-darwin"; ext="tar.gz"
    sha256="5a145656d5067144001bfce6648767fd3254599aa736f1ffdb7fb907760b8ca1" ;;
  darwin-amd64)
    triplet="x86_64-apple-darwin"; ext="tar.gz"
    sha256="aa9183b0e0bfac03c5818895ad18b75001c402d230063898abfe5a58cd413caa" ;;
  linux-arm64)
    triplet="aarch64-unknown-linux-gnu"; ext="tar.gz"
    sha256="0b0bddcfaf42be1f3c56bf929d70defd1a2d96f2577aecbd7029a3734ddb4740" ;;
  linux-amd64)
    triplet="x86_64-unknown-linux-gnu"; ext="tar.gz"
    sha256="165451eaf35f977c0bd6cff1fb93e4fcce0ebd87e90a4b5e976507baf50f4a03" ;;
  windows-amd64)
    triplet="x86_64-pc-windows-msvc"; ext="zip"
    sha256="f418ae83e63046a94a7b5f3a44bf3a169f66e689164856ecee02547131c73931" ;;
  *)
    echo "fetch-rg: unsupported platform $os-$arch; skipping (Grep uses the grep fallback)" >&2
    exit 3 ;;
esac

if [ "$os" = "windows" ]; then
  rg_file="rg.exe"
else
  rg_file="rg"
fi
root="ripgrep-$RG_VERSION-$triplet"
archive="$root.$ext"

mkdir -p "$DEST"
target="$DEST/$rg_file"

# Fast path: the pinned version is already vendored.
if [ -x "$target" ] && "$target" --version 2>/dev/null | head -1 | grep -q "ripgrep $RG_VERSION "; then
  exit 0
fi

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

url="https://github.com/BurntSushi/ripgrep/releases/download/$RG_VERSION/$archive"
curl --proto '=https' --tlsv1.2 -fsSL "$url" -o "$tmp/$archive"

if command -v sha256sum >/dev/null 2>&1; then
  echo "$sha256  $tmp/$archive" | sha256sum -c -
else
  echo "$sha256  $tmp/$archive" | shasum -a 256 -c -
fi

if [ "$ext" = "tar.gz" ]; then
  tar -xzf "$tmp/$archive" -C "$tmp" "$root/$rg_file" "$root/LICENSE-MIT" "$root/UNLICENSE"
else
  # python is available on Windows runners; avoid an unzip dependency.
  python3 - "$tmp/$archive" "$tmp" "$root/$rg_file" "$root/LICENSE-MIT" "$root/UNLICENSE" <<'PY'
import sys, zipfile
archive, dest, *members = sys.argv[1:]
with zipfile.ZipFile(archive) as zf:
    for member in members:
        zf.extract(member, dest)
PY
fi

install -m 0755 "$tmp/$root/$rg_file" "$target"
install -m 0644 "$tmp/$root/LICENSE-MIT" "$DEST/rg-LICENSE-MIT"
install -m 0644 "$tmp/$root/UNLICENSE" "$DEST/rg-UNLICENSE"

# Same development signing as the Cercano binaries; no-op without an identity.
if [ "$os" = "darwin" ] && [ -x "$SCRIPT_DIR/codesign-if-available.sh" ]; then
  "$SCRIPT_DIR/codesign-if-available.sh" --development "$target" || true
fi

"$target" --version >/dev/null
echo "fetch-rg: vendored ripgrep $RG_VERSION at $target"
