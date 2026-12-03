#!/usr/bin/env bash
# Computer-use pilot environment (development only). See README.md next to this file.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MODULE="$(cd "$HERE/.." && pwd)"
STATE="${CUPILOT_HOME:-$HOME/.cercano-pilot}"
BIN="$STATE/bin"
mkdir -p "$BIN"

build() {
  echo "building cupilot (branch code) ..."
  (cd "$MODULE" && go build -o "$BIN/cupilot" ./cmd/cupilot)
  echo "building PilotTarget ..."
  swiftc -O -o "$BIN/PilotTarget" "$HERE/target/PilotTarget.swift"
  echo "ok: $BIN"
}

need() { [[ -x "$BIN/$1" ]] || build; }

target_start() {
  need PilotTarget
  if [[ -f "$STATE/target.pid" ]] && kill -0 "$(cat "$STATE/target.pid")" 2>/dev/null; then
    echo "target already running (pid $(cat "$STATE/target.pid"))"
  else
    rm -f "$STATE/target-state.json"
    "$BIN/PilotTarget" "$STATE/target-state.json" >/dev/null 2>&1 &
    echo $! > "$STATE/target.pid"
    for _ in $(seq 50); do [[ -f "$STATE/target-state.json" ]] && break; sleep 0.1; done
    echo "target started (pid $(cat "$STATE/target.pid"))"
  fi
  target_info
}

target_info() {
  local pid; pid="$(cat "$STATE/target.pid" 2>/dev/null || true)"
  [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null || { echo "target not running"; return 1; }
  echo "pid:    $pid"
  echo "state:  $STATE/target-state.json"
  echo "window: run '$0 windows $pid' and use the window_id with '$0 observe $pid <window_id>'"
}

case "${1:-help}" in
  build)  build ;;
  target)
    case "${2:-start}" in
      start) target_start ;;
      stop)  [[ -f "$STATE/target.pid" ]] && kill "$(cat "$STATE/target.pid")" 2>/dev/null; rm -f "$STATE/target.pid"; echo stopped ;;
      info)  target_info ;;
    esac ;;
  state)  cat "$STATE/target-state.json"; echo ;;
  help|-h|--help)
    cat <<EOF
usage: $0 <command>

  build                 build cupilot + PilotTarget into $BIN
  target [start|stop|info]  disposable window that records its own state
  state                 print the target's self-reported state (independent readback)
  <anything else>       passed to cupilot (doctor, observe, tools, windows, call, shell)

Output (screenshots, trees) goes to $STATE/out.
EOF
    ;;
  *) need cupilot; exec "$BIN/cupilot" -out "$STATE/out" "$@" ;;
esac
