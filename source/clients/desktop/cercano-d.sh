#!/usr/bin/env bash
# Use this checkout even when the terminal launcher exports CERCANO_REPO.
# Prefer a published host for default launches. Leave explicit targets alone.
set -euo pipefail
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
APP="$REPO/source/clients/desktop/bin/Cercano.app"
if [[ ! -d "$APP" ]]; then
  echo 'cercano_d: no packaged app found; building it first…' >&2
  "$REPO/source/clients/desktop/build-mac-app.sh" >&2
fi
if [[ $# -eq 0 ]] || [[ $# -eq 1 && "$1" == '--daylight' ]]; then
  state_dir="${CERCANO_DEVELOPMENT_STATE:-${XDG_CONFIG_HOME:-$HOME/.config}/cercano}"
  if [[ -f "$state_dir/current-target.json" ]]; then
    set -- "$@" --dev-host
  fi
fi
# LaunchServices starts the app at / with no shell environment, so pass this
# trusted checkout explicitly; /d resolves it without an inherited value.
exec open -n --env "CERCANO_REPO=$REPO" "$APP" --args "$@"
