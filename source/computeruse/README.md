# Independent computer-use component — policy and development generation

Module `cercano/source/computeruse` (`go 1.26.0`), following the sibling placement in `efforts/cua-computer-use-integration/foundation.md`. The `authorization` package remains a standard-library-only **pure policy evaluator**. The module also contains a bounded memory-only `payloads` core, a transport-independent observation-only [`internal/broker`](internal/broker/README.md) orchestration core with fake-backend integration tests, an unstable shared Go/C# [observation protocol](proto/OBSERVATION.md), and an `internal/service` generated-server adapter tested against the core using fake identity resolution and backends. Reproducible generation uses protobuf/gRPC dependencies. These are not a runnable production broker or authentication implementation. No workspace or authorization-policy changes are required.

## Broker idle-drain admission fence

The existing [`internal/broker`](internal/broker/README.md#bounded-idle-drain-admission)
core now exposes trusted `SetLifecycleBlockers` and `TryBeginIdleDrain` APIs.
A caller-selected positive idle interval gates an irreversible admission latch;
no production timeout or shutdown wiring is selected. Eligibility tracks active
attachments and actual backend calls independently of terminal status and
retained tombstones, plus explicit helper-quiescence confirmation (unknown by
default), nonnegative lease counts and other external activity counts.
Composition must register external work before starting it and serialize complete
snapshots; stale or false assertions provide no shutdown guarantee. Headless
callers are permitted independently of target authorization, and UI lifetime
owns nothing here. The fence grants no target authority, deletes no data and
performs no native teardown, kill, retry or automatic store closure.

## Approved policy

The one Enable prompt covers exactly screen observation, clicking/background input, typing, and bringing windows forward. Authorization persists for that client on this computer until revoked. Clipboard and future capabilities are excluded, not implicitly included when a backend or OS gains a feature.

`authorization` keeps durable authority, consent and committed grant separate from current runtime, caller-validated authenticated attachment, OS/session readiness, local policy, request and operation approval. Enrollment or same-login trust alone grants nothing. Consent and grant must refer to the same exact decision, client/installation binding, approved bundle and current nonzero enrollment/grant revocation generations. Zero, denied, revoked, missing, corrupt, unavailable and unknown record states fail closed. Unknown scope bits in any scope input deny the entire evaluation; there is no masking of unknown bits into an accidental allow, fallback, repair or regrant.

The durable grant has no incarnation/session field or automatic expiry; runtime changes do not erase it. A fresh validated authenticated attachment to the current runtime and interactive session is still required after restart or session change. A remembered grant cannot itself authorize access to another session/computer/client. The result is the intersection of approved grant, request, local policy and available OS capabilities, gated on session readiness and separate operation approval. For a compound operation the caller must require **all** required scopes; a partial `Allowed` result is not authority to perform the full operation.

## Security boundary and next integration gate

All inputs are trusted snapshots, not wire messages. `Attachment.Validated` is an explicit caller assertion that authentication, active attachment membership, OS user/session and runtime binding have already been validated. The evaluator cannot authenticate possession, validate consent provenance, detect a fabricated assertion, or discover whether an attachment was detached after the snapshot. Do not pass arbitrary IPC booleans or identity labels as validated inputs. The separately validated operation-approval result is not inferred from consent or enrollment.

Durable revocation generations must be loaded from current authoritative records and checked for exact equality; advancing either invalidates stale grants/consent/attachments even if another ledger write has not yet completed. **No durable storage is implemented here.** The tests preserve value snapshots across runtime changes; they do not prove disk crash durability, atomic transactions, monotonic generation storage, anti-rollback, or multi-process correctness. The caller must serialize authorization/execution against detach, revocation, policy and readiness changes, prevent generation rollback/wraparound, and define durable commit/recovery behavior. Evaluation alone cannot close check/use races or undo delivered input. A race-test pass is not evidence of those properties.

Next gate: review a trusted loader/attachment adapter and its atomic authorization-to-dispatch boundary, including authenticated current attachment validation, consent provenance, durable revocation/generation loading and fail-closed storage errors. Bootstrap/crypto, native secret stores, endpoint protection, transport, desktop backend, OS permissions, stop/lease/operation records, Go/.NET integration and platform acceptance remain separate work. No host tools, remote executor/conversation authority, transport, desktop, native access or credential handling are introduced. No additional product policy was needed for this narrowly defined evaluator.

Lessons reused from the onboarding state fixture: distinct state records, generation fencing, fresh runtime attachment, exact scope intersection, no consent by trust and fail-closed missing/error states. Its fake coordinator/stores and configurable historical lifetime policies were not copied. This module uses the now-approved durable lifetime only.

## Memory-only sensitive payload retention core

`payloads/` is a standard-library-only, thread-safe in-process retention core for sensitive screenshot, accessibility and typed-input buffers, implementing only the approved memory-only privacy limit in `efforts/cua-computer-use-integration/retention-direction.md`. It is not broker wiring, authentication, a grant/revocation service, durable operation history or a replay/deduplication mechanism.

- Construct with `payloads.New(limits, retention, runtime)`. Retention must be explicitly positive and **at most 60 seconds**. Every capacity limit must be explicitly positive: maximum single payload bytes, client bytes, total bytes, client entries and total entries. There are **no default production quotas** and the direction document's candidate quotas are not adopted. Limits count owned payload lengths/entries, not allocator, map, timer or caller-copy overhead. Empty payloads consume an entry. Admission rejects rather than evicting live payloads when any bound is exhausted; overflow-safe subtraction checks precede allocation.
- A `Key` has fixed-size, nonzero opaque client, attachment and operation identifiers (`[32]byte` each). The **trusted caller** supplies and validates their binding and current authority; the package authenticates nothing. It stores one payload buffer per full key. Different clients/attachments are isolated by exact matching, not by an access-control check. Do not expose these methods directly to untrusted IPC callers. Use a single appropriately scoped instance if a total bound is intended to cover the broker.
- `Put` copies in; `Get` copies out. Do not mutate an input concurrently with `Put`. Subsequent caller mutations cannot alter owned payloads. A live duplicate returns `ErrDuplicate` without overwriting or extending its deadline. Expired/missing/released payloads all return `ErrUnavailable`; no expired payload is recaptured. After release, reinsertion of that key is allowed: absence is **not** permission to execute an operation again.
- `Acknowledge` releases one exact key; `RevokeClient` releases only that client's payloads; `Detach` releases only that client's matching attachment payloads. These are idempotent **payload release helpers only**, not exposed revocation policy or authority management. The caller must serialize release with its authorization/dispatch/admission boundary, prevent subsequent insertions after revocation/detach, and independently maintain operation deduplication and revocation fences. No deny registry, persistent records, recovery, replay, tombstones or tombstone-expiry policy are introduced.
- Deadlines start at the admission clock sample before copy-in. `Get` linearizes at its clock check under the mutex: **at the exact expiry boundary it denies reads**, even if scheduled cleanup is delayed. Copy-out may complete or be used by the caller after that check; client-owned copies are outside deletion control. Reads do not refresh retention. A single active earliest-deadline timer per store clears/drops expired owned buffers even with **no reads or further API calls**. Timer closures capture the store and a generation token, not payload slices, entries or keys; stale stopped callbacks cannot affect replacement values/timers. The store reference is necessary for cleanup, so callers must `Close` abandoned instances rather than relying on GC. `Close` is idempotent, clears/drops all owned buffers, stops its timer and fences queued callbacks; subsequent methods return `ErrClosed`. It does not wait for already queued callbacks to return.
- A nil runtime uses `time.Now` (including monotonic time) and `time.AfterFunc`. An injected `Runtime` must provide a concurrency-safe nondecreasing clock and active scheduler in the same time base; callbacks must never run inline, timers must be nonnil and `Stop` nonblocking. Runtime methods must not reenter the store. This trusted seam enables exact-boundary, idle-cleanup and delayed/stale-callback tests without sleeps. Cleanup scans are bounded by the explicit entry limits; they are not optimized for unreviewed production throughput.
- Errors are static generic sentinels; the core emits no logs, payload hashes or request/result diagnostics. Formatting a store or key is redacted (including `%+v`/`%#v`). Returned byte slices remain sensitive and must not be logged by callers. Buffer clearing is best effort, **not secure erasure**: Go scheduling, mutex contention, process suspension and GC are not hard-real-time erasure guarantees. Expired reads are denied, but a delayed scheduler can delay physical cleanup. There is no swap/crash-dump exclusion, mlock, OS/native protection or proof that compiler/runtime/transient copies are erased. Previously transferred client/history/provider copies remain outside this core's control.

No IPC, backend, native APIs, stores, network, new dependencies, 24-hour nonpayload records, authentication, authority recovery or cross-client access management are implemented. This bounded core does not complete lifecycle/retention integration or any broader phase. Existing generation and authorization limitations still apply; no Windows work is included.

Focused offline verification from the repository root (macOS, installed local Go; no downloads):

```sh
(cd source/computeruse && GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local /opt/homebrew/bin/go test -race ./payloads -count=1)
(cd source/computeruse && GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local /opt/homebrew/bin/go vet ./payloads)
```

Tests cover exact expiry (including delayed callbacks), scheduled cleanup without reads, all early release paths and isolation, duplicates without overwrite/deadline refresh, explicit capacity bounds/reclamation, invalid configuration, closed behavior, stale callbacks, concurrent lifecycle races, redacted diagnostics and caller mutation. The system scheduler smoke test polls internal ownership without triggering expiry through public access. A race-test pass verifies this core's tested concurrency, not broker authorization-to-dispatch atomicity, hard-real-time cleanup or platform erasure.

## Cua window-observation construction and injected exchange

`backend/cua/` provides a standard-library-only typed
`WindowObservationRequest` and shape validation, with a **private** translation
to the fixed `get_window_state` tool name and JSON arguments. The bounded response
decoder is described below. `ExecuteWindowObservation` composes these through an
injected, bounded tool exchange without retries. The
[`internal/cuabridge`](internal/cuabridge/README.md) backend maps opaque target
tokens through trusted composition and normalizes selected sensitive fields into
an internal envelope retained by the broker. Fake-exchange tests exercise the
service-to-broker-to-codec chain. The optional
[`backend/cua/mcpstdio`](backend/cua/mcpstdio/README.md) exchange now uses the
official MCP SDK with pre-decoding frame/session bounds and explicit subprocess
cleanup. Its tests use fake children only; it is not wired to an authenticated
broker or an enabled live backend. Private daemon supervision, native observation,
desktop actions and native authorization remain unimplemented or unverified.
Windows production support and platform acceptance are not included.

The trusted backend supplies positive process/window IDs and a required nonblank
public session label; a caller label is not authenticated identity or authority.
Every request must explicitly choose a positive image long-edge cap, positive AX
node/depth caps, and an AX walk budget of **100–120000 ms** inclusive, even if a
modality is disabled. There are no default production quotas. The source schema
has no maximum for dimension/nodes/depth; the request imposes no invented upper
quotas. The image cap uses `max_image_dimension` to override session/global
settings; zero/native resolution is deliberately rejected as unbounded. The AX
budget bounds the tree walk, not transport or the entire observation lifetime.
At least one of screenshot/tree must be enabled.

Private JSON selects PNG, markdown, explicit screenshot/tree booleans and
`display_only:false`, `full_output:false`, `verbose:false`. A full snapshot means
**no `since`**, not expanded `full_output`. No screenshot output-file path, raw
argument map, tool-name override, query, foreground action or generic tool
forwarder is exposed. Validation errors are static and contain no input values;
request labels/encoded arguments must still not be logged as diagnostics.

`backend/cua/testdata/` preserves exact non-sensitive version/describe stdout
from installed **cua-driver 0.59.1**, with command/environment provenance. This
is source **input-schema evidence only**, not response-shape proof or evidence
that a real observation succeeds. Tests use fixtures only and never launch Cua.

Focused offline verification:

```sh
(cd source/computeruse && GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local /opt/homebrew/bin/go test -race ./backend/cua -count=1)
(cd source/computeruse && GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local /opt/homebrew/bin/go vet ./backend/cua)
```

## Capture metadata shape and consistency only

`capture/` is a standard-library-only pure validator for internal typed metadata,
not a wire contract. `Metadata` preserves opaque capture/frame IDs, int64
process/window selectors and image dimensions, and float64 scale.
`ValidateShape` rejects empty or whitespace-only IDs, nonpositive selectors or
dimensions, and nonfinite/nonpositive scale. Valid IDs are not normalized.
`ValidateConsistency(actual, expected)` validates both shapes, then requires
exact equality of every field (no scale tolerance).

Expected metadata must come independently from a **trusted caller**, not from
untrusted wire labels. Success establishes only shape and consistency, **not
freshness, target liveness, authentication or authorization**. Selectors are not
proof of ownership. This component has no coordinate conversions or bounds
policy, capture registry, age policy, native calls, transport/proto changes,
Cua response parsing or execution. It mutates neither input. Errors are static
and metadata formatting is redacted for all fmt verbs; extracted fields remain
sensitive. This is not an authorization-to-input safety boundary.

Focused offline verification (installed local Go, no downloads):

```sh
(cd source/computeruse && GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off go test -race ./capture -count=1 -timeout=30s)
(cd source/computeruse && GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off go vet ./capture)
```

Tests cover each malformed field (including NaN and both infinities), each field
mismatch, exact matches, invalid actual/expected/both, non-normalization,
non-mutation and redacted diagnostics. They do not establish live-window safety.

## Local certificate validation core (implementation status)

`localauth/certificate.go` is production-source, standard-library-only crypto
validation, not a verification fixture or deployed authentication. Its named
initial `ProfileP256SHA256` (`local-self-signed-p256-sha256-v1`) is a technical
implementation **awaiting security/integration acceptance**, not approval of a
production certificate lifetime or renewal lead default. Neither is selected.

`NewTrustedSPKI` copies an exact P-256 SPKI DER pin from independently
caller-protected authoritative metadata; it checks shape, not provenance. Never
learn this trust input from the certificate under validation. `ValidateCertificate`
parses one untrusted DER certificate (malformed/trailing bytes fail), requires a
self-issued, self-signature-verified SHA256/ECDSA P-256 non-CA leaf, exact pin,
only digitalSignature key usage, exactly the role's sole serverAuth/clientAuth
EKU, and no unknown EKU or unhandled critical extension. Explicit nonzero times
in years 1–9999 and an increasing validity interval are required; acceptance is
strictly `now >= NotBefore && now < NotAfter`, without grace or system roots.
The caller supplies a trustworthy clock; rollback handling is not implemented.

`AssessRenewal` additionally matches the supplied existing signer's **public key**
to the certificate/pin without signing or proving possession. Explicit lead must
be positive and strictly shorter than lifetime. It reports not-due or due
(including the exact lead boundary), never admitting expired/not-yet-valid
certificates. **Neither result approves renewal.** No active-enrollment boolean
can confer authority: the caller must establish current authoritative enrollment
and atomically revalidate enrollment, identity/pin, key/revocation generations,
validity and unchanged consent/grants at publication. Same-key automatic
pre-expiry renewal is the approved policy, not an implemented service here.

Errors are static/redacted and the pin wrapper formats redacted; raw DER/public
key inputs remain caller-owned data and must not be logged. No issuance,
scheduler, registry, native store, TLS/transport, disk publication, grant mutation,
network or new dependency is included. Certificate validation is not TLS peer
possession, session identity, enrollment or desktop authority. In-memory generated
real x509 tests exercise both roles, pin/key/algorithm/purpose/CA/usage/signature
rejection, exact validity/lead boundaries, malformed/trailing DER and diagnostics.

### Narrow server transport-to-attachment bridge

`service.NewLocalAuthResolver` requires a bounded, concurrency-safe
`CurrentBindingLookup`. Each RPC extracts only an actual `localauth.TransportIdentity`
from gRPC peer context, specifically successful **server-side** authentication of
a client. Zero, nil, wrong-type and client-side evidence fail closed; an
`AuthType()` string, metadata, authority or certificate label conveys no trust.
Trusted in-process composition must preserve the authentic peer context.

Successful credential handshakes mint private nonzero per-transport markers.
`TransportBinding` is an opaque comparable handle: copying preserves it, a fresh
connection with the same SPKI gets a different handle, and formatting is redacted.
`PeerSPKI` returns an independent copy. The binding proves handshake instance,
not current liveness or desktop authority. TLS wire behavior and the existing
no-resumption rule are unchanged.

The lookup receives the authenticated key and exact transport binding on **every
RPC**, with no bridge cache or automatic attachment creation. It is trusted
authority and must map only an already-admitted compatible broker attachment
with current enrollment/grants and an explicitly selected validated desktop.
Key-only cross-connection caching, per-RPC attachment allocation and implicit
revival of old bindings on reconnect are prohibited. Missing mappings fail
closed; unauthenticated, denied and incompatible classifications survive while
arbitrary callback errors become static redacted failures.

Composition must fence revocation, explicit detach, session/readiness and other
authority changes against dispatch and retained access, including **all**
attachments affected by shared authority through `Core.ChangeBatch`. That method
invalidates work but does not deactivate attachments: readiness recovery still
requires fresh validation and must not automatically revive old authority or
leases. Transport loss invalidates its connection mapping; it is not explicit
detach, cancellation, proof of stopped work, or an instruction to erase retained
results. Preserve bounded reconciliation and approved retention. Per-RPC lookup
alone is not the dispatch fence. This bridge implements no enrollment, grant
ledger, native/session checks, desktop selection policy, wire attachment API or
runtime wiring.
Tests use genuine synthetic TLS credential handshakes over `net.Pipe` with fake
native preflight, not evidence of native protection or production acceptance.

Focused offline verification (passed on this bounded core):

```sh
(cd source/computeruse && GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local /opt/homebrew/bin/go test -race ./localauth -count=1 -timeout=60s)
(cd source/computeruse && GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local /opt/homebrew/bin/go vet ./localauth)
```

## Development generation/layout

- `proto/cercano/computeruse/development/broker.proto`: explicitly **unstable** development namespace, not stable `v1`. Three public diagnostic strings (fingerprint format, source-bundle SHA-256, build identity) and an identity-only service. Generated service code compiles; no listener or service implementation runs.
- `gen/development/` and `dotnet/Protocol/Generated/`: checked-in generated Go and C# bindings. `dotnet/Protocol` is a minimal `net10.0` library; `dotnet/Consumer` and `cmd/identitycheck` are offline console self-checks, not attached clients.
- `contract/`: reusable standard-library fingerprint implementation promoted from `verification/computer-use-contract/fingerprint.go` with unchanged encoding and attribution. No verification module is imported at runtime. `testdata/fingerprint-vectors.json` preserves the fixture's shared golden vectors (including its historical transport-schema snapshot).
- `identity/`, `proto/sources.go` and C# `SourceIdentity`: fingerprint the explicit complete own source closure, currently exactly the single broker proto with **no imports/WKTs**. Adding an import requires reviewing/updating generation closure checks and both embedded source lists, not silently hashing just the top-level file.
- `testdata/identity.json`: shared serialized identity golden vector. Both generated consumers independently parse and reserialize identical protobuf bytes, recompute the own-source fingerprint, validate fixture vectors and reject mismatched format/source hashes. Build labels are diagnostic only and may differ.

### Fingerprint encoding and limits

Encoding is the fixture's `cercano-contract-source-v1` format (not a stable protocol version): SHA-256 over ASCII `cercano-contract-source-v1` plus NUL, unsigned 64-bit big-endian source count, then sorted records, each with unsigned 64-bit big-endian UTF-8 name byte length, name bytes, text byte length and exact UTF-8 text bytes. Nonempty bundles and unique relative ASCII `.proto` paths are required. No whitespace/newline/Unicode normalization occurs. C# independently implements the same framing using its platform libraries.

Matching source bytes is **not authentication, attachment, consent, semantic compatibility, generated-binding freshness, executor identity or desktop authority**. Generation check mode separately checks binding freshness. Metadata validation grants nothing and never kills/replaces another broker. The existing internal core now requires connection-bound development metadata at trusted `Core.Attach`; construction caches the embedded fingerprint and `identity.Validate` rejects missing, unknown-format or mismatched peers with static `ErrIncompatible` before attachment allocation, capacity or idle-state changes. Build labels are ignored. This is an in-process admission requirement, not a wire attachment protocol: trusted composition must authenticate independently and supply the metadata, never use authority snapshots or observation request labels as identity. The service resolver maps `ErrIncompatible` to sanitized gRPC `FailedPrecondition` (`incompatible development contract`); authentication/denial errors retain precedence. Existing compatible clients keep their status and payloads. Capabilities, typed desktop APIs and authenticated negotiation are deferred.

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

## Explicit Go/.NET observation service wire fixture (Darwin only)

Run `python3 source/computeruse/scripts/verify_service_interop.py` from the
repository root. This separate opt-in gate uses `common.py` offline caches
(default dependency cache: `verification/computer-use-transport/.cache`),
the existing no-source NuGet configuration, locked restore, and a prebuilt
.NET client with exact Grpc.Net.Client 2.76.0. Missing cached dependencies fail;
nothing is downloaded. `--create-locks` is a one-time offline lock creation
operation and refuses to overwrite an existing lock. Other platforms explicitly
fail as unsupported. Ordinary Go tests skip the interop tests unless
`COMPUTERUSE_INTEROP_DLL` (absolute prebuilt DLL) and
`COMPUTERUSE_INTEROP_DOTNET` (installed executable) are supplied.

The Darwin test registers the actual generated observation service adapter over
short Unix sockets in an owned mode-0700 `/tmp` directory (sockets mode 0600),
with bounded in-memory payload storage and deterministic synthetic bytes. Each
server has a fixed pre-established fake attachment/resolver admitted with matching
embedded development metadata: no request target,
caller label, or metadata selects identity. Separate missing/denied/error
resolver servers check status mapping and redaction. The .NET connector uses
Unix sockets only, disables proxies, and owns each NetworkStream; its HTTP
authority is only an HTTP/2 placeholder, never a TCP fallback. Each RPC has a
deadline plus an overall cancellation token; Go bounds the child lifetime and
wait, stops servers, closes listeners/storage, and removes the private directory.

Coverage includes exact payload bytes, duplicate suppression with changed
targets, ACK twice retaining status/replay fences and the client's copy, terminal
cancel stability, DISPATCHED-before-cancel coordination with late backend bytes
suppressed, invalid IDs across all five methods, UTF-8 byte target limits,
unknown operations, backend error sanitization, and bounded absent-socket failure.
Go asserts backend call counts. This verifies **wire lifecycle only**, not
production authority, authentication, deployment, packaging, or desktop capture.
It adds no production listener, helper/host route, persistent store, desktop
driver, or native session.

### Two-client coexistence / first-exit fixture (2026-11-29)

The same command now runs both `TestDotNetObservationUnixInterop` and
`TestDotNetTwoClientUnixIsolationAndFirstExit` with `-race`. The latter uses one
shared core and two distinct admitted attachments with current `identity.Expected`
metadata, two private fixed-success-resolver Unix listeners, an actual generated
Go client B in the parent, and an exec'd generated .NET client A. The dedicated
.NET mode is `dotnet ServiceInterop.dll coexistence <private-A-socket>`; it is a
test fixture, **not** a product CLI or a new service authority mechanism. The
original five-socket lifecycle mode is unchanged.

Channel barriers hold both same-ID/distinct-target observations until both
backends enter. Exact distinguishable bytes and changed-target replays verify
isolation and no redispatch. A ACKs twice and verifies missing payload with an
unchanged replay fence, while B retains its exact bytes and fence. With B's second
execution held, stdin/stdout control markers command A to finish, dispose its
channel, and exit. Stdout EOF is only protocol evidence: an actual synthetic
child closed stdout yet kept the old `Wait` blocked for 101.099666 ms until its
controlled stdin release (reproduced before the fix). A deferred kill cannot run
while that synchronous wait is blocked. The coexistence fixture now separately
observes direct-child `EVFILT_PROC/NOTE_EXIT` through Darwin kqueue with a bounded
wait, makes its final signal **before** the sole synchronous reap, and uses only
owned file stdio (no exec copy-goroutine waits). Cleanup sends at most one final
kill, waits up to three seconds for exit observation, and reports explicit
uncertain cleanup rather than calling `Wait` without exit evidence. A kernel-stuck
or unobservable child may remain unreaped; bounded cleanup is not a claim of
kernel-level termination guarantees. There is no concurrent Wait, post-reap OS
signal, process-group ownership, sleep synchronization, or process enumeration.
The test explicitly calls `core.Detach(A)` **after** successful child exit: this
does not implement an automatic disconnect/detach policy. With fake helper
blockers explicitly quiescent, B must remain DISPATCHED with idle drain false,
then finish exactly and Observe/Fetch a fresh operation successfully. All B IDs
are ACKed twice and replayed without redispatch or payload resurrection. After
all calls join, B alone still prevents drain; explicit detach starts a new idle
interval, and an injected clock proves eligibility at its exact one-second
boundary without sleeps. Cancellation releases backend barriers on failure and
owned Go requests are joined; listeners, child pipes and the private directory
are closed/removed.

`TestCoexistenceEOFExitObservation` uses only the test executable as a direct
child: stdout EOF while alive must time out exit observation without reaping;
controlled exit and timeout/kill cleanup must both reap. The focused synthetic
race check passed five repetitions, and the offline interop gate passed again
with zero .NET warnings/errors after this fix.

This proves bounded fake composition and generated-client coexistence only.
There is no product CLI lifetime owner, native broker/helper lifetime, authenticated
transport-loss reconciliation, native TLS/driver/desktop/credential-store trial,
or production shutdown/default policy here. No trial directory is retained.
The cached offline gate passed with both tests and .NET 0 warnings/errors.

### Development admission verification (2026-11-29)

Using the validated pinned cached `scripts/common.py` configuration on Darwin,
targeted broker/service/cuabridge/identity race tests and vet passed;
`python3 -B source/computeruse/scripts/verify.py` passed the offline full verifier
(all Go race tests/vet, generation checks, Go/.NET consumers); and
`python3 -B source/computeruse/scripts/verify_service_interop.py` passed the
existing fake-authority Go/.NET Unix service lifecycle gate (0 build warnings/errors).
Regression tests cover required/unknown/mismatched metadata, ignored build labels,
no rejected-attempt capacity or idle-state changes, existing-client status/payload
isolation, next compatible admission, all five resolver RPC failures without
dispatch or payload leakage, and matching fingerprints not overriding denial.
No native TLS/store/desktop gate was run; no installs or dependency fetches.
These results establish only approved development stale-definition admission,
not semantic compatibility, native authentication or production security completion.
