# Operation retention and lifecycle — approved privacy limits and design candidate

2026-11-27. The user approved the privacy limits below after clarification of sensitive content and broker-only deletion scope. No production retention implementation is claimed. Engineering bounds and lifecycle mechanisms remain candidates. The user explicitly deferred cross-client access management (one Cercano client managing or revoking another client's permission); this does not approve lost-key recovery/reset or self-revocation implementation. Recovery/reset, self-revocation and rollback policy remain unresolved. The approved persistent desktop grant and pinned mutual TLS direction are unchanged. This addresses the next Phase 1 task; it is not a replacement spec or plan.

## Approved privacy boundary

Approved: sensitive payloads (screenshots, accessibility content, typed input) are memory-only, retained for at most 60 seconds and released earlier on acknowledgement, revocation or explicit detach. No request/result bodies in journals or diagnostics. This is not secure-erasure or swap/crash-dump exclusion proof. Previously transferred client/history/provider copies are outside broker deletion control.

Retain nonpayload operation details for up to 24 hours, then compact. These contain opaque attribution, sequence, generation, timestamps and outcome classification, not window titles, input text, screenshot bytes, raw backend errors or low-entropy content hashes. Revocation authority and duplicate-prevention fences do not expire with result detail. Admission refuses when safety-state capacity is exhausted rather than evicting safety authority.

Alternative: encrypted durable payload recovery would allow retrieval after a broker crash but increases sensitive data at rest and requires encryption/key-deletion and crash-recovery design. It is not recommended for the initial component.

## Proposed engineering bounds, subject to test and review

- Capture: 16 MiB maximum; two retained captures and 32 MiB per client; 128 MiB broker-wide. Apply explicit limits to other sensitive buffers too.
- Outcome detail: 10,000 records per client, 100,000 total, 64 MiB total; whichever bound is reached first. Reserve storage before admission and compact only terminal records.
- Registry: 1,024 identities including tombstones. Never erase revocation to admit another identity.
- At most four operation streams per client, one outstanding operation per stream; strictly increasing sequence numbers. These are engineering candidates, not established throughput results.
- Control lease: 15 seconds, renewable, maximum 60-second tenure before explicit reacquisition. Busy response rather than an unbounded wait queue.
- Admission deadline: at most 30 seconds; check again before dispatch using runtime monotonic time. Restart invalidates deadlines.
- Attachment heartbeat: five seconds; expiry after 15 seconds. Transport loss, explicit detach and cancellation remain distinct.
- Idle shutdown: 120 seconds without live attachments, leases, dispatch or unresolved helper activity. Durable terminal unknown outcomes do not keep the process alive forever.

## No-replay design

Broker-issued streams bind authenticated client, installation, attachment/incarnation and authorization generations. Durably consume a sequence and reserve outcome capacity before acceptance or dispatch. A consumed sequence cannot execute again: return retained status, or `OutcomeExpired` with explicit non-executable semantics after compaction. Never treat absence of retained detail as permission to resubmit.

Close streams irreversibly. Previous-incarnation requests are inadmissible after restart, even when their detailed outcome was evicted. Reconciliation may read retained records but cannot reopen a stream. Current fences are bounded; history cannot become executable through compaction. Exact encoding and crash consistency require design review and tests before implementation.

Persist acceptance and dispatch-start before contacting the helper; persist terminal outcome before reporting durable completion. Recovery never dispatches unfinished work. Accepted records demonstrably not dispatched become interrupted/not-dispatched; records potentially delivered without durable outcome become unknown. ACK permits payload release/detail compaction, never removal of replay or revocation fences. Expired payload is reported expired, not silently recaptured.

### Offline screenshot attempt fence

One screenshot permits one click attempt, consumed at dispatch admission, not
on success. Cancellation observed before admission leaves a still-valid
capture unspent; cancellation or an unknown result after admission never
restores it. The private broker seam supports that consumption under the core
mutex. It keeps a bounded, in-memory capture-ID digest fence for the lifetime of
one Core, including after expiry, revocation or detach. Registration is only for
trusted screenshot publication, never a replayed result or caller-chosen alias.
Live binding details expire at the earlier of the trusted producer's deadline
and 20 seconds from the start of the fresh screenshot request; a click is
refused at or after that instant.
The producer samples the broker runtime clock at request start, not at capture
completion, publication or approval. Zero and future starts are rejected. An
earlier consumption or attachment invalidation retires the details immediately.
Exhaustion refuses new IDs; restarting a Core does not provide durable replay
protection. The cap is for click eligibility, not screenshot payload retention;
the seam stores no screenshot bytes.

The seam is not wired to dispatch: there is no trusted click composition binding
a fresh publication to the authenticated attachment/session and independently
establishing the deadline, current target/actionability, the full required scope
set and separate operation approval (including any foreground decision).
Observation authorization and a point-in-time lease check cannot substitute for
those gates. Any future composition must serialize the checks, valid lease,
operation replay/outcome reservation, capture consumption, dispatch transition
and in-flight accounting under the same admission boundary, retaining execution
accounting until actual completion. The durable design above is unchanged.

## Client loss, leases and cancellation

Explicit detach/stop prevents further dispatch; connection silence alone is not proof that client or input execution stopped. Heartbeat expiry ends actionable attachment authority. Already delivered input cannot be undone. Never grant conflicting control while an old helper operation may still execute: require confirmed quiescence or remain visibly blocked. A killed process or canceled wait alone does not establish that an OS input event cannot still take effect.

First-launcher exit does not terminate another client's authorized work. A retained desktop grant does not retain an attachment, lease or permission to replay operations.

## Remaining policy boundaries

1. Resolved: the user approved memory-only sensitive payloads for at most 60 seconds (earlier release on acknowledgement, revocation or explicit detach), and nonpayload operation details for up to 24 hours. This does not approve durable encrypted payload recovery or expiration of duplicate-prevention/revocation authority.
2. Deferred feature: cross-client access management (one Cercano client managing or revoking another client's permission) remains unavailable and out of scope for implementation now. Lost-key recovery/reset and self-revocation remain unresolved policy questions, not approved implementations; decide their behavior before exposing those operations. Changed keys and inconsistent stores still fail closed.
3. Establish restored-state/rollback handling before durable authority production wiring. Atomic rename does not prove anti-rollback. Do not silently reset generations, erase tombstones or preserve grants through an unapproved repair.

## Required verification

Fault injection at every admission/journal/helper boundary; lost acceptance/result/ACK; eviction then duplicate submission; restart with old IDs; registry saturation; storage failures before dispatch; revoke/dispatch races; fake-clock expiry; two-client isolation; first-client exit; blocked helper quiescence; and payload-free journals/diagnostics. Existing onboarding fixtures and the pure authorization evaluator do not verify this lifecycle.

Source basis: effort spec shared-lifecycle/security sections, onboarding sections 6–8, and delegated read-only inspection of `verification/computer-use-onboarding/coordinator.go` and `source/computeruse/authorization/policy.go`. The privacy approval is recorded above. No tests, native operations, retention implementation or approval of the remaining policy boundaries are asserted here.
