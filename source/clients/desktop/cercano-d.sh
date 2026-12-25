#!/usr/bin/env bash
# Source entrypoint and no-clobber installer template for the Avalonia desktop
# client. Passes arguments through unchanged (--address, --dev-host, --session,
# --observe, --daylight); with no arguments the app performs its normal
# installed-agent discovery. Never singleton startup.
set -euo pipefail
REPO="${CERCANO_REPO:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)}"
APP="$REPO/source/clients/desktop/bin/Cercano.app"
if [[ ! -d "$APP" ]]; then
  echo 'cercano_d: no packaged app found; building it first…' >&2
  "$REPO/source/clients/desktop/build-mac-app.sh" >&2
fi
exec open -n "$APP" --args "$@"
