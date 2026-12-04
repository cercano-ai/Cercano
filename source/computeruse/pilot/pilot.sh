#!/usr/bin/env bash
# Computer-use pilot environment (development only). See README.md next to this file.
#
# Works in two places:
#   - inside the repo (source/computeruse/pilot/pilot.sh): can build and fetch;
#   - deployed to another Mac (~/.cercano-pilot/pilot.sh): runs prebuilt binaries.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
STATE="${CUPILOT_HOME:-$HOME/.cercano-pilot}"
BIN="$STATE/bin"
RUN="$STATE/run"
OUT="$STATE/out"
DAEMON_SOCK="$RUN/cua.sock"

if [[ -f "$HERE/../go.mod" ]]; then
  MODULE="$(cd "$HERE/.." && pwd)"
  LOCK="$(cd "$MODULE/../.." && pwd)/release/cua/cua-driver.lock.json"
else
  MODULE=""            # deployed copy: no sources
  LOCK="$STATE/cua-driver.lock.json"
fi
mkdir -p "$BIN" "$RUN" "$OUT"
chmod 700 "$STATE" "$RUN"

lock() { python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); a=d["assets"]["darwin-universal"]; print({"version":d["version"],"url":a["url"],"sha":a["sha256"],"name":a["name"],"bin":a["binary"]}[sys.argv[2]])' "$LOCK" "$1"; }

driver_path() { echo "$STATE/deps/cua-driver/$(lock version)/$(lock bin)"; }

fetch() {
  local dest; dest="$(dirname "$(driver_path)")"
  if [[ -x "$(driver_path)" ]]; then echo "driver $(lock version) already at $(driver_path)"; return; fi
  [[ -n "$MODULE" ]] || { echo "no driver here; run 'pilot.sh deploy' from the dev machine" >&2; exit 1; }
  local tmp; tmp="$(mktemp -d)"
  echo "fetching $(lock name) ..."
  curl -fsSL -o "$tmp/a.tgz" "$(lock url)"
  local got; got="$(shasum -a 256 "$tmp/a.tgz" | cut -d' ' -f1)"
  if [[ "$got" != "$(lock sha)" ]]; then echo "SHA256 MISMATCH: got $got want $(lock sha)" >&2; rm -rf "$tmp"; exit 1; fi
  mkdir -p "$tmp/x" && tar -xzf "$tmp/a.tgz" -C "$tmp/x"
  mkdir -p "$dest" && cp "$tmp/x/$(lock bin)" "$dest/" && chmod 755 "$(driver_path)"
  rm -rf "$tmp"
  codesign --verify "$(driver_path)" && echo "signature ok: $(codesign -dv "$(driver_path)" 2>&1 | grep TeamIdentifier)"
  echo "installed $("$(driver_path)" --version)"
}

build() {
  [[ -n "$MODULE" ]] || { echo "build only works inside the repo" >&2; exit 1; }
  echo "building cupilot (universal) ..."
  (cd "$MODULE" && GOARCH=arm64 go build -o "$BIN/cupilot-arm64" ./cmd/cupilot \
                && GOARCH=amd64 go build -o "$BIN/cupilot-amd64" ./cmd/cupilot)
  lipo -create -output "$BIN/cupilot" "$BIN/cupilot-arm64" "$BIN/cupilot-amd64" && rm "$BIN"/cupilot-{arm64,amd64}
  echo "building PilotTarget (universal) ..."
  swiftc -O -target arm64-apple-macos13 -o "$BIN/PilotTarget-arm64" "$HERE/target/PilotTarget.swift"
  swiftc -O -target x86_64-apple-macos13 -o "$BIN/PilotTarget-x86_64" "$HERE/target/PilotTarget.swift"
  lipo -create -output "$BIN/PilotTarget" "$BIN"/PilotTarget-{arm64,x86_64} && rm "$BIN"/PilotTarget-{arm64,x86_64}
  cp "$LOCK" "$STATE/cua-driver.lock.json"
  cp "$HERE/pilot.sh" "$STATE/pilot.sh"
  fetch
  echo "ok: $STATE"
}

need() { [[ -x "$BIN/cupilot" && -x "$BIN/PilotTarget" && -x "$(driver_path)" ]] || build; }

cupilot() { need; CUA_DRIVER="$(driver_path)" "$BIN/cupilot" -out "$OUT" "$@"; }

target_start() {
  need
  if [[ -f "$STATE/target.pid" ]] && kill -0 "$(cat "$STATE/target.pid")" 2>/dev/null; then
    echo "target already running"
  else
    rm -f "$STATE/target-state.json"
    "$BIN/PilotTarget" "$STATE/target-state.json" >/dev/null 2>&1 &
    echo $! > "$STATE/target.pid"
    for _ in $(seq 50); do [[ -f "$STATE/target-state.json" ]] && break; sleep 0.1; done
  fi
  echo "pid:       $(cat "$STATE/target.pid")"
  echo "window_id: $(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["window_number"])' "$STATE/target-state.json")"
}

deploy() {
  local host="${1:?usage: pilot.sh deploy <ssh-host>}"
  build
  echo "copying $STATE (binaries, pinned driver, pilot.sh) to $host ..."
  ssh "$host" 'mkdir -p ~/.cercano-pilot && chmod 700 ~/.cercano-pilot'
  rsync -a --delete --exclude out --exclude run --exclude 'target*' "$STATE/" "$host:.cercano-pilot/"
  echo "done. On $host, in a Terminal on its screen: ~/.cercano-pilot/pilot.sh daemon"
}

remote() {
  local host="${1:?usage: pilot.sh remote <ssh-host> [cupilot command...]}"; shift
  local rhome; rhome="$(ssh "$host" 'echo $HOME')"
  local lsock="$RUN/remote-${host//[^A-Za-z0-9._-]/_}.sock"
  rm -f "$lsock"
  ssh -N -o ExitOnForwardFailure=yes -o StreamLocalBindUnlink=yes \
      -L "$lsock:$rhome/.cercano-pilot/run/cua.sock" "$host" &
  local fwd=$!
  trap 'kill $fwd 2>/dev/null; rm -f "$lsock"' EXIT
  for _ in $(seq 50); do [[ -S "$lsock" ]] && break; sleep 0.1; done
  [[ -S "$lsock" ]] || { echo "socket forward failed (is '$host' running 'pilot.sh daemon'?)" >&2; exit 1; }
  echo "forwarded $host:~/.cercano-pilot/run/cua.sock -> $lsock"
  cupilot -socket "$lsock" "${@:-shell}"
}

case "${1:-help}" in
  fetch)  fetch ;;
  build)  build ;;
  daemon) shift; cupilot -socket "$DAEMON_SOCK" daemon ;;
  target)
    case "${2:-start}" in
      start) target_start ;;
      stop)  [[ -f "$STATE/target.pid" ]] && kill "$(cat "$STATE/target.pid")" 2>/dev/null; rm -f "$STATE/target.pid"; echo stopped ;;
    esac ;;
  state)  cat "$STATE/target-state.json"; echo ;;
  deploy) shift; deploy "$@" ;;
  remote) shift; remote "$@" ;;
  help|-h|--help)
    cat <<EOF
usage: pilot.sh <command>

  build                     build cupilot + PilotTarget (universal) and fetch the pinned driver
  fetch                     download + verify the driver pinned in release/cua/cua-driver.lock.json
  doctor | observe | tools | windows | call | shell     run cupilot (private daemon per run)
  target [start|stop]       disposable window that records its own state
  state                     the target's self-reported state (independent readback)

  daemon                    long-running driver daemon on $DAEMON_SOCK
  deploy <ssh-host>         copy the pilot (incl. pinned driver) to another Mac
  remote <ssh-host> [cmd]   drive that Mac's daemon through an SSH-forwarded socket (default: shell)
EOF
    ;;
  *) cupilot "$@" ;;
esac
