# Independent computer-use component — authorization policy slice

Module `cercano/source/computeruse` (Go 1.26.0), following the sibling placement in `efforts/cua-computer-use-integration/foundation.md`. Standard library only, no dependencies or workspace changes. This is a reusable **pure policy evaluator**, not a broker or authentication implementation.

## Approved policy

The one Enable prompt covers exactly screen observation, clicking/background input, typing, and bringing windows forward. Authorization persists for that client on this computer until revoked. Clipboard and future capabilities are excluded, not implicitly included when a backend or OS gains a feature.

`authorization` keeps durable authority, consent and committed grant separate from current runtime, caller-validated authenticated attachment, OS/session readiness, local policy, request and operation approval. Enrollment or same-login trust alone grants nothing. Consent and grant must refer to the same exact decision, client/installation binding, approved bundle and current nonzero enrollment/grant revocation generations. Zero, denied, revoked, missing, corrupt, unavailable and unknown record states fail closed. Unknown scope bits in any scope input deny the entire evaluation; there is no masking of unknown bits into an accidental allow, fallback, repair or regrant.

The durable grant has no incarnation/session field or automatic expiry; runtime changes do not erase it. A fresh validated authenticated attachment to the current runtime and interactive session is still required after restart or session change. A remembered grant cannot itself authorize access to another session/computer/client. The result is the intersection of approved grant, request, local policy and available OS capabilities, gated on session readiness and separate operation approval. For a compound operation the caller must require **all** required scopes; a partial `Allowed` result is not authority to perform the full operation.

## Security boundary and next integration gate

All inputs are trusted snapshots, not wire messages. `Attachment.Validated` is an explicit caller assertion that authentication, active attachment membership, OS user/session and runtime binding have already been validated. The evaluator cannot authenticate possession, validate consent provenance, detect a fabricated assertion, or discover whether an attachment was detached after the snapshot. Do not pass arbitrary IPC booleans or identity labels as validated inputs. The separately validated operation-approval result is not inferred from consent or enrollment.

Durable revocation generations must be loaded from current authoritative records and checked for exact equality; advancing either invalidates stale grants/consent/attachments even if another ledger write has not yet completed. **No durable storage is implemented here.** The tests preserve value snapshots across runtime changes; they do not prove disk crash durability, atomic transactions, monotonic generation storage, anti-rollback, or multi-process correctness. The caller must serialize authorization/execution against detach, revocation, policy and readiness changes, prevent generation rollback/wraparound, and define durable commit/recovery behavior. Evaluation alone cannot close check/use races or undo delivered input. A race-test pass is not evidence of those properties.

Next gate: review a trusted loader/attachment adapter and its atomic authorization-to-dispatch boundary, including authenticated current attachment validation, consent provenance, durable revocation/generation loading and fail-closed storage errors. Bootstrap/crypto, native secret stores, endpoint protection, transport, desktop backend, OS permissions, stop/lease/operation records, Go/.NET integration and platform acceptance remain separate work. No host tools, remote executor/conversation authority, transport, desktop, native access or credential handling are introduced. No additional product policy was needed for this narrowly defined evaluator.

Lessons reused from the onboarding state fixture: distinct state records, generation fencing, fresh runtime attachment, exact scope intersection, no consent by trust and fail-closed missing/error states. Its fake coordinator/stores and configurable historical lifetime policies were not copied. This module uses the now-approved durable lifetime only.

## Offline verification

From `source/computeruse`, using the already installed Go toolchain with race support:

```sh
mkdir -p .cache/go-build .cache/mod .cache/tmp
export GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOWORK=off
export GOCACHE="$PWD/.cache/go-build" GOMODCACHE="$PWD/.cache/mod"
export GOTMPDIR="$PWD/.cache/tmp"
go test ./... -race -count=1 -timeout=30s
go test ./... -cover -count=1 -timeout=30s
go vet ./...
```

Observed 2026-11-27, installed `go1.26.3 darwin/arm64`: race **PASS** (`1.271s`); coverage **PASS** (`0.211s`, **100.0% statements**); vet **PASS** (no diagnostics). Tests cover all known-scope intersections, every excluded bit, denied/corrupt/missing/unknown records, substitution, stale generations, no consent/grant/operation approval, runtime/session changes, fresh attachments and concurrent pure evaluation. Inputs are value-only snapshots; no fakes, native/network access, installation or persistence adapters are used. Go writes only module-local ignored build/temp caches. These results are policy-unit evidence, not native macOS/Windows or full-effort acceptance.
