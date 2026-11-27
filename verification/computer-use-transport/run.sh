#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
source ./env.sh
export GOPROXY=off
go test . -run TestNativeInterop -v -count=1 -timeout=60s
