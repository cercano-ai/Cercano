#!/usr/bin/env bash
# Probe build of the CEF cefsimple sample against the *blocked* candidate
# recorded in ../../browser-build.json. This script never approves a runtime
# for desktop use; it only verifies the archive and builds it in a temp dir.
#
# Usage: build.sh /path/to/cef_binary_..._macosarm64.tar.xz
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
manifest="$here/../../browser-build.json"

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <path-to-downloaded-cef.tar.xz>" >&2
  exit 2
fi

archive="$1"
if [[ ! -f "$archive" ]]; then
  echo "error: archive not found: $archive" >&2
  exit 1
fi
if [[ ! -f "$manifest" ]]; then
  echo "error: manifest not found: $manifest" >&2
  exit 1
fi

field() {
  plutil -extract "blockedCandidate.$1" raw -o - "$manifest"
}

expected_sha256="$(field observedSha256)"
expected_bytes="$(field bytes)"
expected_name="$(field archive)"

if [[ -z "$expected_sha256" || -z "$expected_bytes" || -z "$expected_name" ]]; then
  echo "error: blockedCandidate fields missing in $manifest" >&2
  exit 1
fi

echo "NOTE: probing BLOCKED candidate $(field cef); this does not approve it for desktop." >&2

actual_name="$(basename "$archive")"
if [[ "$actual_name" != "$expected_name" ]]; then
  echo "error: archive name mismatch: got $actual_name, expected $expected_name" >&2
  exit 1
fi

actual_bytes="$(stat -f %z "$archive")"
if [[ "$actual_bytes" != "$expected_bytes" ]]; then
  echo "error: size mismatch: got $actual_bytes, expected $expected_bytes" >&2
  exit 1
fi

actual_sha256="$(shasum -a 256 "$archive" | awk '{print $1}')"
if [[ "$actual_sha256" != "$expected_sha256" ]]; then
  echo "error: SHA256 mismatch: got $actual_sha256, expected $expected_sha256" >&2
  exit 1
fi
echo "verified: $actual_name ($actual_bytes bytes, sha256 $actual_sha256)" >&2

work="$(mktemp -d "${TMPDIR:-/tmp}/cef-probe.XXXXXX")"
echo "workdir: $work" >&2

tar -xJf "$archive" -C "$work"

extracted="$work/${expected_name%.tar.xz}"
if [[ ! -d "$extracted" ]]; then
  echo "error: expected extracted directory not found: $extracted" >&2
  exit 1
fi

cmake -S "$extracted" -B "$extracted/build" -G Xcode \
  -DPROJECT_ARCH=arm64 -DUSE_SANDBOX=ON
cmake --build "$extracted/build" --config Release --target cefsimple -j 10

bash "$here/package.sh" "$extracted"

echo "$extracted"
