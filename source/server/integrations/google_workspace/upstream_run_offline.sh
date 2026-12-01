#!/bin/sh
# Run from repository root, after upstream_prepare.py. No activation or installs.
set -eu
R="$PWD/scratch/google-upstream-runtime"
# Resolve only the prepared venv's pinned data, never ambient Python or host TZ.
TZDATA=$(env -i "$R/venv/bin/python" -I -B - "$R/venv" <<'PY'
from hashlib import sha256
from importlib.metadata import distributions
from pathlib import Path
import sys

prefix = Path(sys.argv[1]).resolve(strict=True)
if Path(sys.prefix).resolve(strict=True) != prefix:
    raise SystemExit("timezone interpreter is not the prepared venv")
site = prefix / f"lib/python{sys.version_info.major}.{sys.version_info.minor}/site-packages"
discovery = site / 'googleapiclient/discovery_cache/documents/tasks.v1.json'
if (not discovery.resolve(strict=True).is_relative_to(prefix) or
        sha256(discovery.read_bytes()).hexdigest() !=
        '904027b4d61bd244d45f9ffaadf8eccf698213bc07c937fbc1556c2040ac1cea'):
    raise SystemExit('Tasks v1 discovery pin mismatch')
zoneinfo = site / "tzdata/zoneinfo"
if not zoneinfo.is_dir() or not zoneinfo.resolve(strict=True).is_relative_to(prefix):
    raise SystemExit("timezone data missing or outside the prepared venv")
# Reject escaping symlinks, including individual data files, before dispatch.
for path in (site, site / 'tzdata', zoneinfo, *zoneinfo.rglob('*')):
    if not path.resolve(strict=True).is_relative_to(prefix):
        raise SystemExit("timezone path escapes the prepared venv")
packages = [d for d in distributions(path=[str(site)]) if d.metadata['Name'] == 'tzdata']
if len(packages) != 1 or packages[0].version != '2026.3':
    raise SystemExit("timezone data must be pinned tzdata 2026.3")
for name in ('UTC', 'zone.tab', 'tzdata.zi'):
    if not (zoneinfo / name).is_file():
        raise SystemExit("incomplete pinned timezone data")
print(zoneinfo.resolve(strict=True))
PY
)
# Preparation guard regressions run separately: the dispatch audit intentionally
# forbids subprocesses. Neither test run writes a git worktree or uses a network.
PYTHONDONTWRITEBYTECODE=1 TMPDIR="$R/tmp" "$R/venv/bin/python" source/server/integrations/google_workspace/upstream_test_prepare.py
PYTHONDONTWRITEBYTECODE=1 TMPDIR="$R/tmp" "$R/venv/bin/python" -O source/server/integrations/google_workspace/upstream_test_prepare.py
exec env -i HOME="$R/home" XDG_CONFIG_HOME="$R/config" XDG_CACHE_HOME="$R/cache" \
  PYTHONTZPATH="$TZDATA" TZDIR="$TZDATA" PYTZ_TZDATADIR="$TZDATA" TZ=UTC \
  TMPDIR="$R/tmp" PATH="$R/venv/bin:/usr/bin:/bin" LANG=en_US.UTF-8 \
  PYTHONNOUSERSITE=1 PYTHONDONTWRITEBYTECODE=1 PYTEST_DISABLE_PLUGIN_AUTOLOAD=1 \
  GOOGLE_APPLICATION_CREDENTIALS="$R/home/absent-adc.json" \
  WORKSPACE_MCP_CREDENTIALS_DIR="$R/home/credentials" \
  FASTMCP_HOME="$R/home/fastmcp" DO_NOT_TRACK=1 OTEL_SDK_DISABLED=true \
  "$R/venv/bin/python" "$R/upstream_strict_runner.py" tests
