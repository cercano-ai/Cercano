# Independent computer-use component — policy and development generation

Module `cercano/source/computeruse` (`go 1.26.0`), following the sibling placement in `efforts/cua-computer-use-integration/foundation.md`. The `authorization` package remains a standard-library-only **pure policy evaluator**. The module now also contains a bounded Phase 1 generation/layout scaffold with protobuf/gRPC dependencies, not a production broker or authentication implementation. No workspace or authorization-policy changes are required.

## Approved policy

The one Enable prompt covers exactly screen observation, clicking/background input, typing, and bringing windows forward. Authorization persists for that client on this computer until revoked. Clipboard and future capabilities are excluded, not implicitly included when a backend or OS gains a feature.

`authorization` keeps durable authority, consent and committed grant separate from current runtime, caller-validated authenticated attachment, OS/session readiness, local policy, request and operation approval. Enrollment or same-login trust alone grants nothing. Consent and grant must refer to the same exact decision, client/installation binding, approved bundle and current nonzero enrollment/grant revocation generations. Zero, denied, revoked, missing, corrupt, unavailable and unknown record states fail closed. Unknown scope bits in any scope input deny the entire evaluation; there is no masking of unknown bits into an accidental allow, fallback, repair or regrant.

The durable grant has no incarnation/session field or automatic expiry; runtime changes do not erase it. A fresh validated authenticated attachment to the current runtime and interactive session is still required after restart or session change. A remembered grant cannot itself authorize access to another session/computer/client. The result is the intersection of approved grant, request, local policy and available OS capabilities, gated on session readiness and separate operation approval. For a compound operation the caller must require **all** required scopes; a partial `Allowed` result is not authority to perform the full operation.

## Security boundary and next integration gate

All inputs are trusted snapshots, not wire messages. `Attachment.Validated` is an explicit caller assertion that authentication, active attachment membership, OS user/session and runtime binding have already been validated. The evaluator cannot authenticate possession, validate consent provenance, detect a fabricated assertion, or discover whether an attachment was detached after the snapshot. Do not pass arbitrary IPC booleans or identity labels as validated inputs. The separately validated operation-approval result is not inferred from consent or enrollment.

Durable revocation generations must be loaded from current authoritative records and checked for exact equality; advancing either invalidates stale grants/consent/attachments even if another ledger write has not yet completed. **No durable storage is implemented here.** The tests preserve value snapshots across runtime changes; they do not prove disk crash durability, atomic transactions, monotonic generation storage, anti-rollback, or multi-process correctness. The caller must serialize authorization/execution against detach, revocation, policy and readiness changes, prevent generation rollback/wraparound, and define durable commit/recovery behavior. Evaluation alone cannot close check/use races or undo delivered input. A race-test pass is not evidence of those properties.

Next gate: review a trusted loader/attachment adapter and its atomic authorization-to-dispatch boundary, including authenticated current attachment validation, consent provenance, durable revocation/generation loading and fail-closed storage errors. Bootstrap/crypto, native secret stores, endpoint protection, transport, desktop backend, OS permissions, stop/lease/operation records, Go/.NET integration and platform acceptance remain separate work. No host tools, remote executor/conversation authority, transport, desktop, native access or credential handling are introduced. No additional product policy was needed for this narrowly defined evaluator.

Lessons reused from the onboarding state fixture: distinct state records, generation fencing, fresh runtime attachment, exact scope intersection, no consent by trust and fail-closed missing/error states. Its fake coordinator/stores and configurable historical lifetime policies were not copied. This module uses the now-approved durable lifetime only.

## Development generation/layout

- `proto/cercano/computeruse/development/broker.proto`: explicitly **unstable** development namespace, not stable `v1`. Three public diagnostic strings (fingerprint format, source-bundle SHA-256, build identity) and an identity-only service. Generated service code compiles; no listener or service implementation runs.
- `gen/development/` and `dotnet/Protocol/Generated/`: checked-in generated Go and C# bindings. `dotnet/Protocol` is a minimal `net10.0` library; `dotnet/Consumer` and `cmd/identitycheck` are offline console self-checks, not attached clients.
- `contract/`: reusable standard-library fingerprint implementation promoted from `verification/computer-use-contract/fingerprint.go` with unchanged encoding and attribution. No verification module is imported at runtime. `testdata/fingerprint-vectors.json` preserves the fixture's shared golden vectors (including its historical transport-schema snapshot).
- `identity/`, `proto/sources.go` and C# `SourceIdentity`: fingerprint the explicit complete own source closure, currently exactly the single broker proto with **no imports/WKTs**. Adding an import requires reviewing/updating generation closure checks and both embedded source lists, not silently hashing just the top-level file.
- `testdata/identity.json`: shared serialized identity golden vector. Both generated consumers independently parse and reserialize identical protobuf bytes, recompute the own-source fingerprint, validate fixture vectors and reject mismatched format/source hashes. Build labels are diagnostic only and may differ.

### Fingerprint encoding and limits

Encoding is the fixture's `cercano-contract-source-v1` format (not a stable protocol version): SHA-256 over ASCII `cercano-contract-source-v1` plus NUL, unsigned 64-bit big-endian source count, then sorted records, each with unsigned 64-bit big-endian UTF-8 name byte length, name bytes, text byte length and exact UTF-8 text bytes. Nonempty bundles and unique relative ASCII `.proto` paths are required. No whitespace/newline/Unicode normalization occurs. C# independently implements the same framing using its platform libraries.

Matching source bytes is **not authentication, attachment, consent, semantic compatibility, generated-binding freshness, executor identity or desktop authority**. Generation check mode separately checks binding freshness. Metadata validation has no connection to `authorization`, grants nothing and never kills/replaces another broker. There is no real or fake attachment protocol here; capabilities, typed desktop APIs and authenticated negotiation are deferred.

## Offline generation and verification

From the repository root (or use absolute script paths from any directory):

```sh
python3 -B source/computeruse/scripts/generate.py --check
python3 -B source/computeruse/scripts/verify.py
# Only after an intentional schema/tool change, review all output:
python3 -B source/computeruse/scripts/generate.py
```

Generation always uses temporary output, including check mode; `--check` rejects missing, extra or changed committed bindings and identity vector. Verification performs two independent generation checks, locked local .NET restores, all Go race tests (including unchanged authorization tests), vet, and builds/runs both console consumers. .NET builds use `--no-restore`; NuGet configuration clears remote sources and disables audit during restore. Existing lockfiles are required. Only for initial creation when **both** lockfiles are absent: `python3 -B source/computeruse/scripts/verify.py --create-locks`; review/retain the resulting locks, then run normal verification. Do not delete locks merely to bypass a mismatch.

Default read caches are `verification/computer-use-transport/.cache/{bin,gomod,nuget}`; writable build/temp/CLI state stays in ignored component `.cache`, with .NET `bin/obj` also ignored. No fixture source is generated or changed. Missing offline dependencies/tools are fatal: **do not provision, fetch, install or enable remote sources**.

Configurable locations (relative directory overrides resolve against the original invocation directory):

| Variable | Default / purpose |
| --- | --- |
| `COMPUTERUSE_CACHE` | component `.cache`, writable build/temp state |
| `COMPUTERUSE_TOOL_BIN` | fixture `.cache/bin`, pinned Go plugins |
| `COMPUTERUSE_GOMOD` | fixture `.cache/gomod`, existing modules |
| `COMPUTERUSE_NUGET` | fixture `.cache/nuget`, existing packages |
| `COMPUTERUSE_GO`, `COMPUTERUSE_PROTOC`, `COMPUTERUSE_DOTNET` | `/opt/homebrew/bin/{go,protoc,dotnet}` executables |
| `COMPUTERUSE_CS_TOOLS` | cached `grpc.tools/2.76.0/tools/macosx_x64`; override for another host |

Executable overrides containing a directory component (for example `./tools/go` or `tools with spaces/dotnet`) also resolve against the original invocation directory, before scripts change working directory. Absolute executable paths are used unchanged. Bare names such as `go`, `protoc` or `dotnet` deliberately retain subprocess `PATH` lookup semantics; use `./go` to select a file in the invocation directory. Defaults remain the absolute `/opt/homebrew/bin/...` paths above. Paths with spaces are single executable paths, not shell commands or command-plus-argument strings.

Focused offline regression (all three overrides, alternate invocation directory, relative/absolute paths with spaces, explicit `./` paths, bare `PATH` names and unchanged defaults):

```sh
python3 -B -m unittest discover -s source/computeruse/scripts -p test_common.py -v
```

Validated pins: module Go **1.26.0**, installed Go **1.26.3** (separate executable patch pin), protoc **34.1**, Go plugins **1.36.11 / 1.6.2**; .NET SDK **10.0.401** (`rollForward: disable`), Grpc.Tools **2.76.0** bundled protoc **31.1**, Google.Protobuf **3.33.1**, Grpc.Core.Api **2.76.0**. The C# compiler version intentionally differs from Go generation. Go runtime dependencies are grpc-go **1.77.0** and protobuf **1.36.11**, with transitive versions/hashes in `go.mod/go.sum`; both .NET projects retain `packages.lock.json`.

Observed 2026-11-27 on darwin/arm64: generation checks, Go race tests/vet, both consumer builds and shared fingerprint/serialized identity/mismatch checks **PASS**; .NET build **0 warnings, 0 errors**. A deliberate generated-binding edit was rejected and restored, followed by a clean check. See `../../efforts/cua-computer-use-integration/generation-verification.md` for exact commands/results and limitations. Earlier authorization-only coverage was 100%; it is historical package evidence, not a new whole-module coverage claim.

No network listener, native stores, OS permissions, desktop actions, host/CLI tool registration or production authentication/endpoints were implemented or exercised. Native Windows was **not run**. Platform/native transport, credential protection, real attachment, atomic authorization-to-dispatch, lifecycle/retention, packaging and later executor integration remain separate gates. This bounded slice does not complete Phase 1/2 or change onboarding policy. The child generation implementation did not update plan statuses; the parent now owns plan-status updates for the completed generation task and the next transport investigation. This is not a claim that the whole checkpoint leaves the plan unchanged.
