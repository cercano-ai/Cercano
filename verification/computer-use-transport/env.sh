#!/usr/bin/env bash
# Source from this fixture directory; all writable caches stay here.
export PATH="/opt/homebrew/bin:$PATH"
export GOTOOLCHAIN=local GOWORK=off
export GOPATH="$PWD/.cache/gopath" GOMODCACHE="$PWD/.cache/gomod" GOCACHE="$PWD/.cache/gobuild" GOBIN="$PWD/.cache/bin"
export GOPROXY=https://proxy.golang.org GOSUMDB=sum.golang.org
export DOTNET_CLI_HOME="$PWD/.cache/dotnet-home" NUGET_PACKAGES="$PWD/.cache/nuget" NUGET_HTTP_CACHE_PATH="$PWD/.cache/nuget-http"
export NUGET_PLUGINS_CACHE_PATH="$PWD/.cache/nuget-plugins"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_NOLOGO=1
export TMPDIR="$PWD/.cache/tmp/"
mkdir -p "$TMPDIR" .artifacts "$GOBIN"
