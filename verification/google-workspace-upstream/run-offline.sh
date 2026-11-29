#!/bin/bash
set -eu
H="$(cd "$(dirname "$0")" && pwd)"
R="$(cd "$H/../../scratch/google-upstream-runtime" && pwd)"
test "$(git -C "$R/upstream" rev-parse HEAD)" = 6df4ad5a9fd1209f1e946c12cdffa64226b5f694
test "$(git -C "$R/upstream" rev-parse HEAD:uv.lock)" = 0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5
test -z "$(git -C "$R/upstream" status --porcelain --untracked-files=all)"
mkdir -p "$R/tmp"
I="$(mktemp -d "$R/tmp/probe.XXXXXX")"
mkdir -p "$I/home" "$I/config" "$I/cache" "$I/tmp"
# env -i removes inherited Google, proxy, cloud, tracing, and credential settings.
# Fresh per-run directories are retained only in ignored scratch for inspection.
exec env -i HOME="$I/home" XDG_CONFIG_HOME="$I/config" XDG_CACHE_HOME="$I/cache" \
  TMPDIR="$I/tmp" PATH="$R/venv/bin:/usr/bin:/bin" LANG=en_US.UTF-8 \
  PYTHONNOUSERSITE=1 PYTHONDONTWRITEBYTECODE=1 PYTEST_DISABLE_PLUGIN_AUTOLOAD=1 \
  GOOGLE_APPLICATION_CREDENTIALS="$I/home/absent-adc.json" \
  WORKSPACE_MCP_CREDENTIALS_DIR="$I/home/credentials" \
  FASTMCP_HOME="$I/home/fastmcp" DO_NOT_TRACK=1 OTEL_SDK_DISABLED=true \
  "$R/venv/bin/python" "$H/offline_runner.py" "$@"
