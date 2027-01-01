# Phase 1 — bounded independent-component foundation inventory

Date: 2026-11-27. Status: **documentation inventory only; interoperability and security gates remain open**.

## Scope and authority

Read `AGENTS.md`, `CLAUDE.md`, this effort's `spec.md` and `plan.md`, and `efforts/client-side-tool-execution/{spec,plan}.md`. A bounded `find efforts source release -name AGENTS.md -o -name CLAUDE.md` returned no additional instruction files. The execution-location documents are interface-alignment input, not implemented-contract evidence or permission to import that branch.

User-approved direction for this task: **Unix-domain gRPC on macOS; named-pipe gRPC on Windows, subject to bounded Go/.NET interoperability proof; separate enrollment and desktop-operation grants. No production authentication decision is approved.** Transport selection does not approve credentials, authorization policy, endpoint naming/protection, or credential storage.

Only this file was created. No broker, authorization, retention, grant, proto, consumer, or packaging implementation was added. No Git operations, installation, dependency fetching, generation, builds, tests, desktop actions, OS permission changes, or persistent settings changes were performed. Branch/SHA/worktree cleanliness were not independently verified in this run (Git operations were prohibited); “main code” below means the inspected source in this supplied independent worktree, not a verified branch assertion. Earlier plan checkmarks and historical trials are not new verification.

Phases 1–7 remain independent of the execution-location branch; Phases 8–9 require its verified contracts. This inventory does not complete all Phase 1 tasks, especially authentication, lifecycle/resource policy, baselines, or platform proof. Spec/plan were not edited.

## Intended future adapters versus inspected implementation

| Boundary | Intended execution-location contract (planning, not an existing API) | What the inspected code actually provides |
|---|---|---|
| Invocation | Authenticated executor registration/reconnection, advertised capabilities, persisted host/client selection, conversation/workspace binding and ownership generation | `source/proto/agent.proto:1203–1225` has legacy `InvokeToolRequest` (name/JSON) and `InvokeCapabilityRequest` (name/JSON/work_dir), not those trusted binding fields. A targeted search for `Executor|executor|ownership_generation|ExecutionBinding` in that file returned no matches. This is bounded negative evidence, not a repository-wide absence claim. |
| Shared capability seam | Host routes an authorized operation to the selected executor; only that executor attaches to its local broker | `source/server/internal/capabilities/capability.go:130–158` defines `Call` with args, WorkDir, ConversationID, permission callback, progress and host `Services`, plus `Capability.Execute`. This is a server-internal implementation surface, not an importable independent broker API or authenticated executor binding. |
| Agent adapter | Preserve selected executor and trusted invocation identity across every supported entry point | `source/server/internal/capabilities/agentadapter/adapter.go:61–84` copies WorkDir/ConversationID from context, supplies Services, and uses an allow-all callback because the loop already gates W/X. Existing tiers (`capability.go:15–33`) are not desktop consent or enrollment authority. Do not reuse their read-only classification as screen-observation consent. |
| External entry points | Honor trusted routing/approval context or reject unsupported client execution; no host fallback | `source/server/internal/server/invoke_capability.go:9–19` forwards name/args/work_dir to toolSvc and returns errors in the response. `internal/server/server.go:2674–2716` separately handles legacy InvokeTool, rejecting coexistence mode and otherwise executing a registered tool. Neither inspected handler establishes the proposed computer-use authority boundary. Surrounding transport authentication was not audited here. |
| Observation versus ownership | Observer cannot claim execution or submit another executor's outcome | `source/proto/agent.proto:41–50` explicitly describes AttachConversation as observe-only and SubscribeTasks cancellation as not stopping execution. Observation is not executor enrollment or a desktop grant. |
| Automatic context and delegation | Host remains orchestrator; selected workspace/executor context propagates into prompt preparation, workers and nested delegation | `source/server/internal/dispatch/engine.go:302` still calls `e.ctxLoader.PrependContext(spec.WorkDir, prompt)`. This single source anchor is not a complete routing audit. Execution-location spec's “Audit evidence and remaining tracing” expressly leaves worker builtins, nested delegation, project discovery/skills and direct filesystem/Git bypasses for further tracing. |
| Correlation and recovery | Original execution ID, acceptance/progress/outcome/cancel/ack/reconciliation, stable executor plus process incarnation; no duplicate input | Execution-location plan Phases 3–5 specify these as targets. The inspected RPC/capability seams above do not establish them. Broker-local records must be independently designed and later mapped to the remote records; no exactly-once OS side-effect claim. |

Sources of intended behavior: `efforts/client-side-tool-execution/spec.md`, “Execution and workspace contract”, “Permissions and security”, and “Disconnects, results, and process exit”; its plan Phases 3–5; this effort's spec “Foundation and scope” and plan Phase 8. Exact wire shape remains that effort's responsibility. No new public adapter interface is being declared implemented here.

### Proposed future adapter responsibilities (names illustrative, not committed symbols)

1. **ExecutionBindingVerifier**: accept only a trusted execution-location invocation context; verify authorized executor, process incarnation, conversation/workspace binding, ownership generation, operation identity and host approval. Reject missing, stale, substituted or unsupported bindings. A string supplied by a local caller cannot satisfy this interface.
2. **SelectedExecutorDesktopAdapter**: advertise supported computer-use operations on the selected executor; resolve its local desktop session, negotiate the local broker contract, and submit under separately scoped local desktop authority. No second remote listener, new remote router, temporary model-driven host-local path or client-to-host forwarding.
3. **OperationCorrelationAdapter**: map remote execution IDs and acknowledgements to broker session/incarnation/operation IDs; carry progress, cancel requests, retained status and reconciliation. On uncertainty query the original operation, never resubmit input as recovery. Cancellation, detachment, remote disconnect and process loss are distinct.
4. **CaptureTransportAdapter**: preserve capture ID, target, coordinate frame, dimensions, scale, timestamp and bytes through the existing executor transport to the host's configured vision destination. Enforce agreed limits/redaction/logging and expose unavailable/unsupported states without switching machines.

These adapters belong at integration boundaries, not inside the Cua backend or terminal rendering code. Host credentials, model access, conversation history and general workspace execution remain outside the broker.

## Identity and authorization boundaries

**Independent local path:** OS user/interactive desktop session → authenticated local client attachment → broker-issued local session/incarnation and operation IDs → explicit local desktop grants. Client display names or test-operation labels provide attribution only. Local enrollment/attachment authorization is separate from permission to observe a screen, send background input, take foreground control or use any future clipboard/automation feature. An enrolled client must not thereby gain desktop permission; an existing workspace grant or W/X approval is not a desktop grant.

**Later conversation path:** host-authenticated executor/process → persisted conversation/workspace/ownership binding → exact approved remote execution → trusted integration adapter → separately authorized local broker operation. Local credentials/grants must not mint host authority, select another executor or conversation, or authorize arbitrary remote claims. Peer-locality alone authenticates neither an approved application nor its requested scope. A broker can outlive its launching client without becoming a general persistent executor.

The future contract must distinguish local-only direct use from trusted integrated use and reject caller-supplied conversation/executor labels as authority. Integration must explicitly map local/remote identities and outcomes rather than let an optional metadata field silently elevate local clients. How that trusted binding is conveyed and validated remains a security design choice, not an approved token format.

### Required integration prerequisites, not blockers to independent development

- Verify actual execution-location foundation revision and worktree state when integration is authorized; review implemented contracts and security evidence, not only these planning documents.
- Verified executor authentication/enrollment, pairing/revocation, stable machine identity versus process incarnation, and explicit client-side consent; observers cannot register or substitute results.
- Persisted selected-machine binding, ownership generation and capability negotiation; stale/unavailable/revoked/unsupported execution fails without host fallback.
- Exact-operation host approval plus independently scoped local desktop consent; binding validation for all admitted model, external, worker and nested-delegation paths. Reject paths lacking authenticated context.
- Original-call correlation, duplicate suppression, acknowledgement/reconciliation and honest unknown outcomes across **both** remote executor and local broker boundaries; no replay after response loss.
- Capture/vision bytes and metadata transport, limits, protected diagnostics, and declared vision-processing destination. Local screenshot success alone proves neither remote routing nor local-only model processing.

Unrelated workspace extraction/UI/container tasks need not finish before independent local development. Complete conversation acceptance still requires the relevant routing, propagation, security and recovery gates (this effort's plan Phases 8–9).

## Existing module, generation and package conventions

### Source/build conventions inspected

- `source/server/go.mod:1–6,25–26`: module `cercano/source/server`, Go 1.26.0, gRPC v1.77.0/protobuf v1.36.11, with a local patched keyring replacement. `source/clients/cli/go.mod:1–6,53–57`: separate Go 1.26.0 CLI module depends on server and replaces it with `../../server`. This is a development module convention, not proof of an independently released broker module.
- Server `internal` packages cannot be imported directly by the separate CLI module; broker clients must be exported from an independent module without depending on host service containers. Existing source roots listed by `ls source`: clients, enterpriseapi, proto, server. No proposed component tree was created.
- `source/proto/generate.sh:27–65` pins Go generators v1.36.11/v1.6.2, adds GOPATH/bin, installs missing plugins, and generates agent/modelhost bindings into `source/server/pkg/proto`. It has no C# generation step. Do **not** run it under this task's no-install/no-edit restriction.
- `source/server/Makefile`: `proto` calls that script, `test` runs `go test ./...`; default VERSION executes `git describe`, build signs opportunistically, and dev kills/restarts processes. No make target was run. They are not safe read-only probes for this task.

### Packaging conventions and gaps

| Inspected source | Reusable convention | Gap for shared desktop component |
|---|---|---|
| `release/homebrew/cercano.rb.in:1–29`, `cercano-{agent,cli}.rb.in:1–27` | Convenience formula depends on agent and CLI; distinct command ownership, SHA256 release artifact, Monterey/arm64 scope. Formula explicitly calls this a coordinated release set, not an atomic or exact-version upgrade. Installation does not start/stop/restart an agent. | These are explicitly non-publishing fixtures with runtime/migration acceptance pending. No broker dependency, private helper, permission identity, or multi-client upgrade policy is established by them. |
| `release/chocolatey/cercano.nuspec.in:20–29`, `cercano-agent.nuspec.in:20–24` | Dependency meta-package with version substitution, separate executable ownership; warns about active processes and unsigned executable. | Need independent shared dependency owned by neither consumer, compatibility rules, retention when one client uninstalls, and signed Windows distribution. Current unsigned warning cannot satisfy signed-component acceptance. |
| `release/chocolatey/chocolateyInstall.ps1.in:1–9`, `chocolateyBeforeModify.ps1.in:1–7`, `chocolateyUninstall.ps1.in:1–9` | Install/uninstall use `Assert-CercanoPackageNotRunning`; before-modify is **WarnOnly**, not the veto, to preserve rollback. No process stop/start. | Template comments record Chocolatey removing shims before uninstall refusal (possibly leaving shim absent until retry). This is source-reported historical behavior, not tested here. Shared broker/helper process ownership and client coexistence need native upgrade/repair/uninstall proof; do not simply kill active sessions. |
| `.github/workflows/update-homebrew.yml:3–54`, `package-chocolatey.yml:5–107` | Manual release workflows, packaging tests, release provenance/digest validation and artifact packaging. Homebrew verifies published provenance; Chocolatey validates inputs and uses supplied SHA256 for release download. | Extend existing machinery with component artifacts/dependencies and tests rather than assume a new publishing channel. No workflows were run or releases downloaded. |
| `.github/workflows/release-macos.yml:1–19,168–217,349–358,489` | Signed/notarized Apple Silicon pipeline and evidence checks; separate experimental Windows artifact. | Workflow explicitly lacks Windows signing infrastructure and notes pending full Windows coverage. Existing macOS binary signing does not prove a new broker/helper's stable identity, notarization or shipped-path Accessibility/Screen Recording attribution. |

Still needed: pinned Cua artifacts and provenance/source correspondence, licensing/notices, telemetry/update disablement verification, helper isolation, stable installation/discovery layout, repair/upgrade/uninstall tests, and real multi-consumer dependency lifecycle. No existing Cua package or Avalonia dependency implementation was verified in this bounded inventory. Linux production support and the full Avalonia application remain out of scope.

### Concrete proposed locations (not existing or approved release identifiers)

Use a sibling component, not a CLI subpackage or server-internal extraction:

| Proposed path | Purpose |
|---|---|
| `source/computeruse/go.mod` | Independent module candidate `cercano/source/computeruse`, initially matching Go 1.26.0. CLI/server can use explicit local `require`/`replace` for development following the existing CLI convention; production module publication/version mapping still requires review. No new go.work required. |
| `source/computeruse/proto/cercano/computeruse/v1/broker.proto` | Client-neutral broker service/messages; proposed proto package `cercano.computeruse.v1`, Go package `cercano/source/computeruse/pkg/proto/computerusev1`, C# namespace `Cercano.ComputerUse.V1`. `v1` path is a namespace candidate, not a declaration of stable compatibility. |
| `source/computeruse/proto/generate.sh` | Proposed component-only, pinned/no-auto-install generation entry point. Generate Go/C# from the same schema, fingerprint and build identity; fail clearly when prerequisites are missing. Do not extend broad AgentService with local desktop APIs. |
| `source/computeruse/pkg/proto/computerusev1/`, `pkg/client/` | Generated Go bindings and reusable local transport/discovery client. No imports of server/internal, model clients or host secrets. |
| `source/computeruse/cmd/cercano-desktop-broker/`, `internal/{broker,transport,backend/cua}/` | Future independent executable, local transport and replaceable private backend; these are placement proposals only. |
| `source/computeruse/dotnet/Cercano.ComputerUse.Protocol/{Cercano.ComputerUse.Protocol.csproj,Generated/}` | Generated C# protocol library; propose net8.0 for the first console compatibility check using the installed SDK. Pin Google.Protobuf/Grpc.Net.Client/Grpc.Tools versions after dependency review; none chosen or restored here. |
| `source/computeruse/dotnet/InteropConsumer/InteropConsumer.csproj`, `cmd/interop-server/`, `interop/` | Minimal explicit-local .NET console consumer, Go fake service, shared fixtures/results and future platform tests. No Avalonia UI and no desktop backend. |
| `source/clients/cli/internal/computeruse/` | Future explicit-local discovery/readiness adapter only; no model tool registration or temporary host fallback. |
| `source/server/internal/computeruseadapter/` | Future trusted integration seam after execution-location verification, not implemented now; selected executor code will use the exported local client. |
| `release/homebrew/cercano-computer-use.rb.in`, `release/chocolatey/cercano-computer-use.nuspec.in` | Proposed independent package identifiers/templates within existing machinery. Consumer manifests would declare dependencies. Final installed paths, helper layout, signing identity and version compatibility remain unapproved. |

## Read-only tooling probes and actual results

Executed on this supplied host; exit 0 for the probe script. Session environment only (not saved settings):

```sh
export GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
uname -srm
for t in go dotnet protoc protoc-gen-go protoc-gen-go-grpc grpc_csharp_plugin; do
  command -v "$t" || true
done
go version
go env GOPATH
dotnet --list-sdks
dotnet --list-runtimes
protoc --version
for t in protoc-gen-go protoc-gen-go-grpc grpc_csharp_plugin; do
  p="$(go env GOPATH)/bin/$t"
  if [ -x "$p" ]; then "$p" --version; else printf '%s: absent\n' "$p"; fi
done
```

| Probe | Observed result |
|---|---|
| `uname -srm` | `Darwin 25.5.0 arm64` |
| Go | `/opt/homebrew/bin/go`; `go version go1.26.3 darwin/arm64`; GOPATH `/Users/bryancostanich/go` |
| .NET | `/Users/bryancostanich/.dotnet/dotnet`; SDKs `8.0.420`, `10.0.203`; Microsoft.NETCore.App and Microsoft.AspNetCore.App runtimes `8.0.26`, `10.0.7` |
| protoc | `/opt/homebrew/bin/protoc`; `libprotoc 34.1` |
| Go protobuf plugins | Neither on PATH. Executable probes at GOPATH/bin report `protoc-gen-go v1.36.11` and `protoc-gen-go-grpc 1.6.2`, matching repository pins. |
| C# gRPC plugin | `grpc_csharp_plugin` absent from PATH and GOPATH/bin. No wider filesystem/package-cache search was performed. It might be supplied by a future pinned Grpc.Tools restore; its absence here is not proof it is nowhere installed. |

No Go/.NET dependency-cache completeness, NuGet packages, named-pipe library, C# generation or actual build compatibility was verified. Installed SDK/protoc versions alone do not establish interoperability. No Windows host/VM/runner was contacted or supplied for this task; cross-compilation would not prove native named-pipe, ACL or session behavior.

Other actual inspection commands were `cat`/`Read` for the listed instructions/specs/plans/modules/generator/Makefile/templates, `nl -ba`/`sed` for bounded capability/adapter/RPC slices, `grep -nE` for module replacements and gRPC/protobuf versions, workflow provenance/signing anchors, the proto terms noted above and dispatch `PrependContext`; and `ls source` / `ls efforts/cua-computer-use-integration`. All were read-only; long combined outputs were supplemented with bounded reads/searches rather than treated as complete evidence.

### Baseline status

No module baseline tests ran: this was a documentation/read-only task, with no dependency fetching or other file writes authorized. There are **no new or pre-existing test failures established by this run**, and no performance/desktop acceptance evidence. Once separately authorized and dependencies are pre-provisioned, candidate targeted commands (not executed) are `go test ./internal/capabilities/... ./internal/server/...` from `source/server` and the selected CLI adapter tests from `source/clients/cli`, with `GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off`. Isolate writable build caches/artifacts then; do not run the Makefile merely for a baseline.

## Exact next bounded interoperability proof (not run)

**Question:** Can the intended Go broker serve the same generated gRPC contract to Go and .NET consumers over a macOS Unix socket and a native Windows named pipe, without a TCP listener? This is a transport/generation proof, not broker or authentication implementation.

Prerequisites: separately authorize creation/build/execution of the proposed isolated interop fixtures; pre-provision pinned dependencies and C# tooling without automatic network restore; provide a disposable native Windows user-session test host. Obtain explicit review of any new named-pipe transport dependency and its license. Current SDKs are sufficient to attempt a macOS console fixture once those dependencies exist, not sufficient to assert it builds today.

1. Create a **test-only** tiny schema/service under the proposed `interop/` tree with unary Echo (text, random nonce, synthetic byte payload and fixed dimensions/scale/capture ID) and a server-streaming two-event method. Use no real screenshots, backend, credentials, grants, model calls or privileged actions. The capture-shaped fields test byte/metadata fidelity only.
2. Generate Go and C# bindings from exactly that schema with pinned tool/plugin/package versions and record full commands, descriptor hash and runtime versions. Use explicit plugin paths; preflight failures must not install anything. `protoc --csharp_out` alone does not generate gRPC service stubs; supply a verified `grpc_csharp_plugin` or a pinned pre-provisioned Grpc.Tools build path.
3. Start one fake Go gRPC server on a fresh private test endpoint: Unix listener under a temporary owner-only directory on macOS; native named-pipe listener under a unique test name on Windows. Proposed Windows candidate is a reviewed Go pipe listener bridged as `net.Listener`; no specific library has been approved or proven. No TCP fallback. Temporary isolation is a fixture safeguard, **not approved production endpoint protection/auth**.
4. Connect a Go client and a .NET `Grpc.Net.Client` consumer to that same server. For .NET, propose `SocketsHttpHandler.ConnectCallback` returning a Unix-domain `Socket` stream on macOS and `NamedPipeClientStream` on Windows, with HTTP/2 gRPC. This is the hypothesis to prove, not verified platform behavior. Any cleartext/test-only channel choices stay inside the fixture and do not decide production security.
5. Both clients must round-trip the same nonce and exact 256 KiB deterministic byte payload (hash equality), preserve capture metadata, and receive two ordered stream events. Give each RPC a 5-second deadline; cancel one stream and verify the server observes termination. Connect two clients concurrently, close the first, and assert the second still gets Echo. Verify endpoint-unavailable failure within the deadline, with no TCP listener or fallback. This does not test broker lifecycle, record recovery, authentication or grants.
6. Bound the entire fixture to 60 seconds, kill only its owned child process on teardown, remove only its private endpoint/artifacts, and retain sanitized version/command/assertion logs. Never probe the real desktop or reuse an existing broker endpoint. Repeat natively on Windows; a macOS pass alone does not approve the named-pipe choice.

Proposed command interface after these fixtures exist (not executable source today): component generation entry point with a no-install preflight; `GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off go test ./interop/... -run TestGoDotnetLocalTransport -count=1 -timeout=60s` from `source/computeruse`; `dotnet build dotnet/InteropConsumer/InteropConsumer.csproj --no-restore` as its explicit prerequisite. The test would launch the built .NET DLL, never `dotnet run` with implicit restore. On Windows use equivalent process environment and the same test. Missing cached packages require a separately approved provisioning step, not relaxing offline controls. Exact plugin/dependency pins and final generation argv must be recorded when that fixture is reviewed; no generation command is claimed to have succeeded here.

**Current result: NOT RUN / NOT PROVEN on either platform.** C# gRPC generation tooling is not available at the probed locations; dependency availability is unverified; fixture source does not exist; Windows access is missing. A failure to carry HTTP/2 over either proposed stream must return for review, not trigger silent TCP or another transport choice.

## Unresolved security choices and platform blockers

These require bounded design/security review and, where material, user approval before implementation:

- Production local authentication: enrollment trust/bootstrap, client identity/possession proof, revocation, reconnect and credential lifetime; whether/how OS peer credentials contribute. Do not equate same UID with approved application identity. Keep enrollment grants separate from desktop grants.
- Credential storage and access: macOS Keychain / Windows protected-store alternatives, availability under actual launch identity, recovery and rotation. Existing server keyring use is not approval to share host credentials with this component.
- Desktop-session discovery and endpoint protection: user/session naming, directory ownership/mode, socket replacement/symlink and stale endpoint defenses; named-pipe ACLs, server/client identity validation, remote-pipe exclusion, multi-session/impersonation/integrity-level boundaries. Unique endpoint names alone are not authentication.
- Grant scopes and UX: observation/background input/foreground/clipboard distinctions; exact-operation approval, isolation of observations/results, visible active control and stop, denied/revoked access. No grant schema or policy implemented or approved here.
- Future trusted binding: how execution-location authority reaches the broker without accepting self-asserted executor/conversation claims, including stale generation/process rejection and delegated propagation.
- Bounded retention/acknowledgement and crash behavior: count/byte/time limits, reservation/backpressure, unknown outcomes after crash, lost-client handling, control-lease expiry and idle shutdown. No values selected; no replay or exactly-once claim.
- Sensitive capture policy: payload/retention limits, protected diagnostics, coordinate/capture validation and explicit vision destination; transport success is not privacy acceptance.
- **macOS blocker:** no shipped broker/helper package identity or real signed launch-path permission evidence. Need approved disposable native trials of Accessibility/Screen Recording attribution, revocation and update behavior; current host tooling does not confer permission to run them.
- **Windows blockers:** no native platform access in this run, unproven named-pipe HTTP/2 interoperability, endpoint/privilege/session behavior and signed package lifecycle; current release workflow explicitly lacks Windows signing infrastructure. Need authorized Windows environment and signing arrangements, not unsigned acceptance or a privilege bypass.
- **Packaging blocker on both platforms:** no pinned/private helper provenance/notices and no verified telemetry/update disablement, clean install/repair/shared upgrade/uninstall or consumer-dependency retention evidence. Existing fixtures/pipelines are starting conventions, not acceptance of a new component.

Next authorized step should be the isolated transport proof above after tooling/platform prerequisites and fixture execution are approved. Production security and lifecycle work remain separate decisions; no broker/auth/retention/grant implementation is authorized by this inventory.
