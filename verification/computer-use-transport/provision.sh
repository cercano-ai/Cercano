#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
source ./env.sh
[[ "$(dotnet --version)" == 10.0.401 ]]
[[ "$(protoc --version)" == 'libprotoc 34.1' ]]
go install google.golang.org/protobuf/cmd/protoc-gen-go@v1.36.11
go install google.golang.org/grpc/cmd/protoc-gen-go-grpc@v1.6.2
go mod download
dotnet restore dotnet/Consumer.csproj --configfile NuGet.Config --locked-mode
