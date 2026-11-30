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
