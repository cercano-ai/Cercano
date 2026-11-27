#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
source ./env.sh
export GOPROXY=off
[[ "$(dotnet --version)" == 10.0.401 ]]
[[ "$(protoc --version)" == 'libprotoc 34.1' ]]
mkdir -p gen/csharp
protoc -I proto --plugin=protoc-gen-go="$GOBIN/protoc-gen-go" --plugin=protoc-gen-go-grpc="$GOBIN/protoc-gen-go-grpc" --go_out=gen --go_opt=paths=source_relative --go-grpc_out=gen --go-grpc_opt=paths=source_relative --descriptor_set_out=.artifacts/echo.pb proto/echo.proto
dotnet build dotnet/Consumer.csproj --no-restore -c Release
cp dotnet/obj/Release/net10.0/Echo.cs dotnet/obj/Release/net10.0/EchoGrpc.cs gen/csharp/
go build -o .artifacts/server ./cmd/server
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -o .artifacts/server-windows-amd64.exe ./cmd/server
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go test -c -o .artifacts/interop-windows-amd64.test.exe .
dotnet build dotnet/Consumer.csproj --no-restore -c Release -p:PlatformTarget=x64 -o .artifacts/dotnet-windows-compile
