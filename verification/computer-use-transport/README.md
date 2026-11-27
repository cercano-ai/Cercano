# Go/.NET native-local gRPC transport feasibility fixture

**Transport feasibility only — NOT security acceptance, production broker work, or native Windows verification.** All data is synthetic. No desktop APIs, authentication, enrollment, grants, production proto, OS settings, global installs, TCP listener, or TCP fallback are included. The `http://fixture.invalid` channel address supplies HTTP/2 authority only: `SocketsHttpHandler.ConnectCallback` is the sole connector and creates a Unix socket (macOS) or `NamedPipeClientStream` (Windows). Unsupported OSes throw. The Go server uses Unix sockets or `go-winio` respectively.

## Reproduce on this macOS host

Run from the repository root (downloads/restores are confined to this fixture):

```sh
cd verification/computer-use-transport
bash provision.sh
bash build.sh
bash run.sh
```

Provision installs only pinned Go generator executables into `.cache/bin`, downloads Go modules through `https://proxy.golang.org` with `sum.golang.org` verification, and restores NuGet packages from `https://api.nuget.org/v3/index.json` in locked mode. Build/run set `GOPROXY=off`; .NET builds use `--no-restore`. No SDK is downloaded: `GOTOOLCHAIN=local`, SDK `10.0.401` with roll-forward disabled, and the already installed `protoc` must report `libprotoc 34.1`. `env.sh` sets all Go module/build/bin, NuGet packages/HTTP/plugin caches, .NET CLI home and TMPDIR under `.cache`; disables .NET telemetry/first-run experience; adds the installed Homebrew executable directory. Existing installed SDK resolution is retained. Provision requires network; build/run require provisioned dependencies.

`build.sh` generates Go bindings using protoc 34.1, C# bindings via pinned Grpc.Tools MSBuild integration, and a descriptor set. Generated sources are retained in `gen/` (C# copies under `gen/csharp`; compiled originals in `dotnet/obj`). It builds the macOS server and .NET client, cross-compiles the Go server **and test harness** to Windows/amd64 PE executables, and compiles .NET portable managed code with x64 targeting. The latter is **not** a Windows RID publish, self-contained executable, or native Windows test. No .NET runtime/SDK packs were installed.

## Coverage and bounds

`interop_test.go` starts one synthetic Go server with a 60-second hard server lifetime and a 50-second parent context; `go test` has a 60-second outer timeout. The server is killed/waited and its private temporary socket directory removed on completion. Relative socket paths avoid macOS Unix-socket path-length limits in deep worktrees.

- Go and .NET clients share the live server; .NET opens two concurrent, independently created channels, then closes the first and verifies the second still works.
- Exact 256 KiB deterministic bytes, synthetic capture ID, dimensions, scale, coordinate frame, nonce, and `x-fixture` request/response metadata are checked.
- Both clients check ordered server-streaming events and EOF. These are synthetic messages, not actual operation lifecycle semantics.
- .NET explicitly cancels an open event stream after its first event. Within one second of requesting cancellation, and before its five-second stream deadline, it requires a server stream `context.Canceled` observation recorded before the server deadline. Stream deadline/other observations cannot satisfy this gate. Only after this passes does it expire a separate unary RPC (250 ms), require client `DeadlineExceeded`, and poll independent unary observations for at most one second. Unary server context may honestly be `Canceled` **or** `DeadlineExceeded`: peer cancellation can win the server timer race. Reasons are printed, not relabeled as server deadline expiry.
- Every .NET RPC, including echo, normal stream, stats, unary wait, and absent-endpoint echo, receives the 40-second overall token. The explicit stream cancellation source is linked to it. Each RPC also has an explicit deadline; polling and delays are bounded, and the harness bounds process lifetime.
- Go and .NET probe absent native endpoints with 500 ms deadlines; only `Unavailable`/`DeadlineExceeded` are accepted. The custom dialers have no network fallback.
- Tests do not inspect network traffic or claim DNS/network sandbox enforcement. Download traffic is expected during provisioning only.

## Observed results — 2026-11-27

Host probes: `go version go1.26.3 darwin/arm64`; .NET SDK `10.0.401`, runtime `10.0.12`, RID `osx-arm64`; `dotnet --info` reports Mac OS X 26.5. Commands above were executed successfully. Final recorded build: both .NET compilations had **0 warnings, 0 errors**; Go server and Windows server/test compilation succeeded.

### Review regression and root cause

Before modifying the implementation, a bounded in-process gRPC probe (`TestLegacyAggregateAcceptsStreamExpiry`, 5-second test timeout) deliberately omitted explicit stream cancellation, allowed its 100 ms deadline to expire, then expired a unary wait after 30 ms. The unmodified `Stats.Sequence >= 2` gate accepted both completions in **0.13 s**:

```text
REPRODUCED: old aggregate gate accepts stream deadline expiry without explicit cancellation
```

Root cause: both handlers deferred increments of the same `ended` counter, irrespective of `ctx.Err()`, and the client polled the aggregate only after the unary deadline test. Two deadline-driven completions therefore masqueraded as successful explicit cancellation plus expiry. Merely checking `Canceled` is also insufficient: a client deadline may send peer cancellation before the server's timer fires. The fix combines separate per-operation/reason observations with a prompt stream-only gate well before the stream deadline, before even starting the unary test. The fixture proto now returns typed `Observations` rather than overloading packet sequence.

The retained `TestSuppressedCancellationCannotPassPromptGate` verifies rejection before stream expiry and demonstrates that the eventual two completions would still fool the old gate. Observed server reasons in this regression were `stream:{canceled:1} unary:{canceled:1}`—evidence of the deadline/cancellation race, not explicit cancellation success.

Commands executed after the fix, using existing scripts/cache only (no provisioning/restore):

```sh
bash build.sh
source env.sh
go test ./cmd/server -v -count=1 -timeout=5s
bash run.sh
TRANSPORT_FIXTURE_NEGATIVE=1 bash run.sh
```

Build succeeded with **0 warnings, 0 errors** in both .NET compilations; Go macOS server and Windows server/test compilation succeeded. The regular run passed in 1.41 s, reporting:

```text
Server context reasons: stream canceled=1, before-deadline=1, deadline=0; unary canceled=1, deadline=0
PASS .NET: 256KiB bytes/capture+RPC metadata; two concurrent channels; first close; ordered events; prompt stream cancellation and separate unary expiry observed by server; absent endpoint bounded; no TCP
PASS Go: exact echo+RPC metadata, ordered stream, absent endpoint; payload SHA256=d30eb241f95e7c37c033251a78eae1610ac9b02dc99625442158180d35818c1b
```

The negative run uses a fresh server and `--suppress-stream-cancel` to omit explicit cancellation while retaining the stream's five-second deadline. The harness requires a nonzero .NET exit containing `prompt stream cancellation not observed before deadline`; unexpected success or another error fails the regression. It passed in 2.08 s (including startup), proving that the gate rejects missing cancellation without waiting for expiry or running the unary test:

```text
PASS negative regression: suppressed stream cancellation rejected promptly, before stream deadline
```

`file .artifacts/*exe` identified both Go outputs as `PE32+ executable (console) x86-64, for MS Windows`. They were **not executed**. Native Windows named-pipe HTTP/2 interoperability, cancellation, isolation, cleanup, handle lifetime, pipe ACL/ownership/squatting, and multiple-client behavior remain unverified. The portable .NET code compiles Windows API calls on macOS; compilation cannot establish runtime semantics.

SHA256 of `proto/echo.proto`: `1c2739036cb13e48a00c5ffacc439411d04d6f8ea066ece4ccc6ea35e962ca44`.
SHA256 of generated `.artifacts/echo.pb`: `894af91b671db1c374979aa137f538ed8b3b508da561a5ba7a5b597ab13f3921`.

## Dependency pins and provenance

| Component | Version | Provenance / role |
|---|---|---|
| Go | installed 1.26.3; module 1.26.0 | No toolchain auto-download |
| protoc | installed 34.1 | Existing executable, checked before generation |
| protoc-gen-go | 1.36.11 | `google.golang.org/protobuf/cmd/protoc-gen-go` via Go proxy |
| protoc-gen-go-grpc | 1.6.2 | `google.golang.org/grpc/cmd/protoc-gen-go-grpc` via Go proxy |
| grpc-go | 1.77.0 | `google.golang.org/grpc`, Apache-2.0 |
| Go protobuf runtime | 1.36.11 | `google.golang.org/protobuf`, BSD-3-Clause |
| go-winio | 0.6.2 | `github.com/Microsoft/go-winio`, MIT; Windows pipe transport |
| Grpc.Net.Client / Common / Core.Api | 2.76.0 | NuGet, grpc/grpc-dotnet, Apache-2.0 |
| Grpc.Tools | 2.76.0 | NuGet, grpc/grpc, Apache-2.0; includes protoc **31.1** and grpc_csharp_plugin, `macosx_x64` tooling used successfully on this host |
| Google.Protobuf | 3.33.1 | NuGet, protocolbuffers/protobuf, BSD-3-Clause |
| Microsoft.Extensions.Logging.Abstractions / DependencyInjection.Abstractions | 8.0.0 | Transitive NuGet, dotnet/runtime, MIT |

`go.mod` pins transitive x/net, x/sys, x/text and genproto versions; `go.sum` records runtime module hashes; generator versions are pinned in `provision.sh` and their downloads are checked by the Go checksum database. `dotnet/packages.lock.json` pins all direct/transitive NuGet resolutions and content hashes; `Consumer.csproj` uses exact-version ranges. Local `.nuspec` package metadata identifies upstream revisions: grpc-dotnet `c52862d2be28c252a20786e08b82c48edcbf7325`, Grpc.Tools/grpc `f5ffb68d8a2fd603dff16287e90a4ac571e1fec6`, protobuf `a8d85ffbc7158660b4247f732371d1b07780510e`, dotnet/runtime `5535e31a712343a63f5d7d796cd874e563e5ac14`. Hashes and package metadata support reproduction, not a supply-chain/security audit. Existing installed protoc/SDK provenance was not revalidated.

## Cleanup and limitations

Successful test runs remove their server process and temporary socket directory automatically. Build artifacts/caches are deliberately retained locally and ignored by `.gitignore`; source, generated bindings and lockfiles remain reviewable. To remove only disposable fixture output, from this directory, after tests exit:

```sh
rm -rf .cache .artifacts dotnet/bin dotnet/obj
```

Re-run provisioning after cache cleanup. Do not delete or alter host SDKs or shared package caches. This proof does not establish production endpoint naming/protection, peer identity, credentials, authorization, revocation, replay protection, session/grant semantics, malicious-local-user resistance, workload/resource limits, packaging, production payload limits, or desktop behavior. Socket directory mode and pipe defaults are fixture mechanics, not approved security policy. No spec/plan completion is implied and no repository-wide tests were run.
