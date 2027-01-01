# Local component progress — 2026-11-29

This is implementation evidence, not native or milestone acceptance. The approved
plan's incomplete tasks remain incomplete; Windows and conversation-routing
acceptance remain separate, deferred gates.

## Parent cleanup diagnostics

Checkpoint `837a07899778` adds bounded allowlisted parent diagnostics alongside
managed progress. Parent phase, exit event, signaling, wait, witness and recorded
ownership-resource close outcomes do not change PASS or directory-inspection
requirements. Advisory diagnostic-pipe close errors retain their previous ignored
behavior and are not included in the ownership-resource close field.

The parent ran `python3 -B source/computeruse/scripts/verify_tls_app_interop.py`:
Go fixture checks/build, locked .NET build (zero warnings/errors), managed fake
checks and 17 Python tests passed. After review-driven test/documentation
refinements, all 17 Python tests passed again. Independent scoped review found
no blocking behavioral regression. No native trial or retained-directory access
was performed. The native TLS crash cause remains unproven; historical managed
`complete` progress does not prove process cleanup or native acceptance.

## Process-local control leases

Checkpoint `6698867d93c6` adds opt-in lease coordination within the broker mutex.
Both lease limits are explicit; no production duration is selected. Capability
copies preserve identity, expiry is checked at exact deadlines, renewals cannot
exceed original tenure, and stale tokens cannot release successor leases.
Acquisition refuses while actual backend executions or external helper/activity
blockers remain unresolved. Detach and authority invalidation revoke the lease
under the existing lifecycle lock. External snapshots cannot erase internal
ownership.

Independent review found no confirmed defects and ran focused broker race tests
and vet. The parent subsequently ran
`python3 -B source/computeruse/scripts/verify.py`: generation checks, Go race
tests/vet, Go/.NET shared checks, and the .NET build passed (zero warnings/errors).

This is coordination only. A lease is not desktop permission; `ValidateLease`
is not atomic action-dispatch admission. Future action composition must recheck
authorization and lease ownership and register actual in-flight work under the
same synchronization boundary. Helper quiescence remains a trusted assertion,
not native evidence. The plan's action-sequence lease task remains in progress.

## Authenticated resolver bridge

`service.NewLocalAuthResolver` consumes only exact server-side transport evidence
minted by completed credential handshakes. An opaque per-transport binding
separates fresh connections even with the same public key. A mandatory trusted
lookup runs on every RPC and must return an existing compatible attachment with
current enrollment, grants and explicit validated desktop binding. The bridge
allocates no attachment, grants no authority and adds no wire identity fields.

Independent review found no implementation defect and ran focused race/vet and
repeated synthetic-handshake checks. It identified documentation conflating
transport loss with explicit detach; the comments/README were corrected.
Connection loss removes the mapping, not retained operation results by default.
`ChangeBatch` invalidates work, not attachment identity; fresh validation after
readiness recovery and complete shared-authority invalidation remain composition
obligations. Native preflight and binding lookup remain injected trust boundaries.

## Typed observation readiness

The development observation service now includes `GetReadiness` with an empty
request and separate support/availability enums. It requires the existing
resolver and exact active core attachment. Missing/erroring providers and
invalid or contradictory snapshots yield unknown. An affirmative response is
not authorization, a lease, a reservation or a promise of subsequent success.
The query allocates no operation and changes no payload or lifecycle state.

Generated Go/C# bindings, identity fingerprint and independent shared readiness
vectors were updated. Independent review found no blockers and ran full offline
`verify.py` and fake-authority `verify_service_interop.py`, both passing. The
provider is injected, memory-only and nonblocking under the core mutex; this does
not implement native readiness detection. Shared authority invalidation and
fresh validation after recovery remain composition responsibilities.

## Source-grounded click construction and explicit subprocess environment

Checkpoint `286248d0d534` adds a pure private window-pixel single-left-click
request builder. It requires explicit target, capture, delivery and image bounds;
coordinates are validated without scale/frame conversion. Pinned Cua 0.59.1
schema/source excerpts support the closed request subset. Independent review and
focused offline race tests/vet passed. Parent comparison against the pinned
public source found only excerpt-range/blank-line discrepancies, which were
corrected. No action execution entry point or MCP tool allowlist expansion was
added. Valid construction is not target validity, capture freshness or authority.

Checkpoint `b122a6700567` requires an explicit copied `LaunchConfig` for the
owned MCP subprocess. Nil environments are rejected; an explicitly empty
environment stays empty. Synthetic child tests verify fixed arguments, exact
environment delivery, exclusion of parent sentinels, validation before spawn
and mutation isolation. Existing signal-before-reap ownership is unchanged.
Independent review found no blocking findings and ran focused race tests/vet;
Linux/Windows compilation checks are not native-platform acceptance.

The parent ran `python3 -B source/computeruse/scripts/verify.py` after both
changes: generation checks, Go race tests/vet and shared Go/.NET checks passed;
the .NET build had zero warnings/errors. No production environment allowlist or
verified telemetry/update suppression is selected by this API. No driver,
native TLS retry, desktop action or retained-trial-directory access occurred.

## Conservative structured action reports

`cua.DecodeActionReport` decodes only the pinned shared ActionResult structured
record, not a complete click response or MCP envelope. It retains typed reported
effect/route, optional delivery/count and evidence kinds, while discarding raw
summaries, details, hints, error strings and suggested calls. Explicit positive
byte, nesting and list bounds apply; malformed/duplicate/unknown fields and
source-invariant violations fail with static errors. Reported confirmation is
not independent effect verification, target attribution or authorization.

Independent review compared the exact pinned public contract and found no
blocking findings. Focused offline backend race tests and vet passed. The
broader producer-chain investigation was stopped without a completed report;
no conclusion about every click response or internal action_result serialization
is claimed. No action dispatch, retry/escalation or MCP allowlist expansion was
added. The stricter documented object/null fast_path handling does not silently
ignore malformed non-object values.

## Required helper opt-out configuration

The Cua-specific `NewProcess` now rejects launch configurations missing any of
`CUA_DRIVER_RS_TELEMETRY_ENABLED=false`, `DO_NOT_TRACK=1`, or
`CUA_DRIVER_RS_UPDATE_CHECK=false`. Each must occur exactly once; conflicting,
malformed or alternative assignments fail before factory creation/spawn. No
settings are inserted or overwritten. This supersedes the earlier acceptance
of explicitly empty environments for Cua launches, without selecting which
other environment variables trusted composition may supply.

Pinned-source inspection establishes recognized values and opt-out precedence;
synthetic subprocess tests establish delivery of the configured environment.
Neither establishes existing-daemon configuration, complete startup-path coverage,
artifact/source correspondence, or network-wide suppression. The plan item stays
in progress pending those gates.

Independent review found no enforcement defect and reproduced a configuration
formatting disclosure with synthetic sentinels. A permanent regression failed
before the value-receiver formatter fix and passed afterward. Normal formatter-
dispatched diagnostics are redacted; direct fields, serialization and Go's
formatting bypasses are not protected. Focused race tests/vet and the parent's
full offline verifier passed after the fix; .NET built with zero warnings/errors.
No native trial, driver invocation or retained-directory access occurred.

## Request identifier integrity and background text construction

Checkpoint `1d2a0d33e054` rejects invalid UTF-8 observation/click session labels
and click capture identifiers before JSON encoding. The reproduced defect let
encoding replace malformed bytes, silently changing identifiers. Regression
coverage preserves valid Unicode, whitespace and escaping exactly, and verifies
invalid observation sessions never reach the exchange. Independent scoped review
and offline backend race tests/vet passed.

Checkpoint `b07f458d2994` adds a private, pure window-background `type_text`
request builder with seven closed wire fields, explicit positive target/session
shape, caller-selected text-byte cap and delay bounds. Empty text is permitted
by the inspected upstream string parser; valid text, including newline/Tab and
Unicode, is preserved without normalization. This does not assert that the driver
will preserve text unchanged: upstream sanitization and real Return/Tab synthesis
are documented in the backend README. It adds no execution API or transport
allowlist entry, foreground escalation, clipboard behavior or permission policy.

Independent review verified all ten new source-excerpt ranges against pinned
commit `80687f6acf4be10997f1d80cd7db1cb974775d9d`, found no actionable findings,
and ran `go test -race ./backend/cua -count=1` and `go vet ./backend/cua` with
`scripts/common.py`'s offline cache/environment. These are request-construction
checks, not native focus, target validity, delivery or desktop acceptance.

## Phase 4 macOS helper provenance

The [offline evidence gate](../../release/cua/README.md) records the source
revision and historical version separately for a `darwin-arm64` candidate.
Metadata validation does not qualify a release. The artifact pin, architecture,
digest, source correspondence, licenses/notices and optional-component
exclusions are still unverified; the Phase 4 provenance checklist remains open.

## Concurrent Go/.NET consumers and first-client exit

The opt-in Unix service fixture now also runs
`TestDotNetTwoClientUnixIsolationAndFirstExit`: a generated Go client and a
separate .NET process use distinct fixed attachment resolvers against one core.
Both same-ID observations must enter before backend release; distinct payloads,
per-client ACK/replay behavior and backend counts verify isolation. The .NET
client disposes its channel and exits before the test explicitly detaches its
attachment. The Go client's blocked operation then completes and fresh work
succeeds. Explicit fake helper quiescence and an injected clock demonstrate both
surviving-client drain rejection and final idle eligibility.

Review found stdout EOF followed by synchronous Wait could block before deferred
cleanup. A bounded synthetic child reproduced this before the fix. The fixture
now observes Darwin NOTE_EXIT before its sole reap, with bounded observation and
cleanup attempts and no post-reap signaling. Unobservable/kernel-stuck children
remain possible and are reported as uncertain, not guaranteed cleaned up.

`python3 -B source/computeruse/scripts/verify_service_interop.py` passed both
race-enabled wire tests; .NET built with zero warnings/errors. Focused synthetic
exit tests passed five race-enabled repetitions; independent focused re-review
found no findings. The parent also ran the full offline component verifier
successfully. These results do not establish actual CLI integration, native TLS,
production disconnect policy, enrollment/grant stores, or desktop access. The
Phase 5 coexistence task remains partial rather than accepted.

## Offline one-click capture consumption

Added a private broker-mutex consumption seam, disabled unless both lifetime
ID and label-byte bounds are configured. It matches the trusted publication's
attachment, session, window/process and image dimensions. The last cancellation
check is at admission under the mutex. After a successful consume, unknown
outcome or cancellation cannot reopen the ID. Expiry and authority invalidation
retire live details without reopening the ID, even on another attachment.
No production action dispatch consumes the binding.

The private seam caps click eligibility at 20 seconds from the start of the
fresh screenshot request, sampled by the trusted producer on the broker runtime
clock. Completion, publication and approval do not reset the age. Zero or future
starts and publications at or past the effective deadline are rejected. The
producer's independently established deadline still wins if earlier; admission
rejects at equality even when cleanup is delayed.

Dispatch now carries the typed screenshot candidate through the existing
late-result checks. Only after a successful payload Put does it attempt private
registration for the ticket attachment, under the publication mutex. Dispatch
supplies its own start + 20 seconds as the deadline. No candidate or registrar
rejection changes the observation. This does not establish current native
target validity, actionability, operation approval or a production click route.

Offline race tests and vet passed via `source/computeruse/scripts/common.py`
for `./internal/broker ./internal/cuabridge`. A blocked fake backend and broker
clock exercise expiry and invalidation during dispatch; other cases cover
private single use, attachment isolation and publication failures.

Focused race tests and vet passed via `source/computeruse/scripts/common.py` for
`./internal/broker ./capture ./authorization ./backend/cua`. The synthetic tests
cover consumption, not action delivery or durable/restart replay protection.

## Outstanding boundaries

- Protected native endpoints, peer provenance and explicitly selected desktop
  validation, readiness/invalidation and actual shipped permission attribution.
- Authoritative enrollment/grant loading and durable revocation, transaction and
  recovery behavior; no implicit reset, regrant or rollback repair.
- Production authenticated attachment composition and native readiness providers;
  a transport key or informational readiness is not desktop/conversation authority.
- Actual action dispatch, target/capture validation, operation approvals and
  truthful delivery/effect/unknown outcomes.
- Private helper provenance, notices, configuration, lifecycle and packaged
  telemetry/update-disablement verification.
- Signed packaging, install/upgrade/uninstall and native Go/.NET acceptance.
- Deferred Windows native acceptance and execution-location conversation routing.

Blocked native acceptance does not prevent further authorized offline component
implementation. No push or merge is authorized by these results.

### Foreground click approval (synthetic admission only)

One per-operation decision may authorize both effects: “Bring this window forward and click this target once.” Foreground admission requires both the click and bring-forward grants, plus approval for that exact attachment, operation, window, capture, image point, and foreground delivery. Background approval never escalates. Admission checks the lease, current target evidence, and capture deadline before consuming the capture. Trusted composition must supply those facts; the tests do not authenticate a prompt or establish live target validity. No user interface or native click route is enabled.
