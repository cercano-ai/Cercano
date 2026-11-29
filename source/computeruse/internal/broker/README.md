# Internal observation broker core

`broker` is production-source orchestration, not a listener or a native backend.
It composes the existing `authorization.Evaluate` and `payloads.Store` behind an
Observe-only backend interface. Tests supply fake authority and fake backends.
There is no default security policy, transport, authentication implementation,
Cua implementation, native API, persistent store, proto change, remote routing,
recovery/reset, lease or input operation here. Phase 3 remains in progress.

## Composition and fence contract

Trusted composition constructs the payload store with explicit byte/entry limits
and retention (at most 60 seconds), constructs Core with explicit attachment and
operation capacities and terminal-detail retention (at most 24 hours), and calls
Attach only after authenticating the peer. Attachment pointers are runtime-only
capabilities, not credentials; transport code must map authenticated connections
to them, never deserialize them or expose Attach/Change to request handlers.
The trusted client key groups payload quotas. No identity labels, Validated flag
or authorization.Input appear in observation requests.

Each attachment receives a trusted Authority adapter. Its Snapshot must provide
current authenticated membership, runtime/session binding, consent/grant and
revocation generations, OS readiness, local policy and operation approval.
The core forces ScreenObservation as the requested scope. These inputs are not
made trustworthy by the evaluator. Snapshot must be bounded/nonblocking and
must not reenter Core. Composition must serialize **every relevant authority
change** through ChangeBatch with the complete affected-attachment list before
acknowledging them externally. Change is a single-attachment wrapper, appropriate
only when exactly that attachment is affected. The core cannot infer shared
authority dependencies. ChangeBatch validates the entire nonempty list (rejecting
nil, foreign-core and detached capabilities) before mutation; invalid input or a
nil callback leaves authority, records and payloads untouched. Duplicate entries
are harmless and the callback runs once. Mutation and all invalidations hold the
same core lock; the callback must be bounded, nonblocking, nonpanicking and must
not reenter Core. Composition must not independently mutate adapter state
concurrently. These are locking/invalidation hooks, not a durable
revocation implementation or an approved recovery policy.

Admit reserves a permanent ID fence and returns a transient Ticket. Dispatch
rechecks authorization and context under the same lock and changes Admitted to
Dispatched. That transition is the exact dispatch-admission fence. Change and
Detach before that transition prevent dispatch. After it, the backend call may
begin or continue even after Change/Detach returns: cancellation is advisory,
not native quiescence. Change/Detach invalidate in-flight records under the lock
and block subsequent result publication; Detach also denies future admission,
Fetch and ACK for that attachment. They release stored payloads for the affected attachments without touching
unlisted attachments. This is **not atomic OS authorization**;
external session/readiness changes and native races remain adapter responsibilities.

A successful result is an observation, not proof of native effect. Backend errors,
post-dispatch cancellation and failed payload publication become static Unknown.
Pre-dispatch cancellation becomes NotDispatched. Neither permits re-execution of
the ID. A synchronous Dispatch may still wait on a backend that ignores its
context; Cancel and Detach do not wait for it. No backend-stopped claim is made.

## Retention and isolation

Operation IDs are fixed-size opaque values scoped to the trusted attachment.
Concurrent duplicates receive status without a new ticket. Tickets can be
submitted more than once, but only one can pass the dispatch transition. No
request target, result body, raw backend error, identity label or content hash
is stored in operation records. Records hold static status and lifecycle handles.
Tickets hold transient request targets: callers must release them when finished.

All sensitive results, including metadata and accessibility trees, must be in
the backend's returned byte envelope; the core stores them only via payloads.Store.
The backend transfers exclusive ownership of that buffer on return; the core
clears it after copying or discarding it. The adapter is responsible for bounding
transient backend allocations and not retaining request/result copies. Request, Ticket, Attachment and Core formatting is redacted for both pointers
and values, including `%v`, `%+v` and `%#v`. Core uses pointer-backed state so
value formatting does not copy its mutex; copying a Core aliases the same state,
not a new runtime. Arbitrary caller/backend logging is not secured.

Fetch returns a caller-owned copy for exactly one attachment/operation. ACK
releases that payload only and is idempotent. Neither operation dispatches or
recaptures. Payload expiry is actively enforced by Store. Terminal detail becomes
Expired at its stored deadline (inclusive), checked by Status, duplicate Admit,
duplicate Dispatch and late completion even if the timer callback is delayed.
Scheduled cleanup also expires detail without API traffic; stale callbacks cannot
revive expired detail or affect other records. The minimal replay fence remains
forever in this Core. New uses Go monotonic time; NewWithRuntime accepts an
optional trusted `payloads.Runtime` clock/scheduler (nil uses Go time). Its Now
must be nondecreasing, share the scheduler time base, and be concurrency-safe;
AfterFunc must never run inline and must schedule cleanup without API traffic.
Runtime methods must not reenter Core, and Timer.Stop must be nonblocking.
The seam is for trusted composition/testing, never request-controlled. Payload
retention remains independently enforced by the supplied Store. Pending records remain bounded by the same permanent capacity.
Attachment tombstones and replay fences are never evicted, even after ACK,
expiry or detach. Saturation refuses new admission **before backend dispatch**.
Payload capacity is separately checked at publication; failure yields Unknown,
not a retry or fabricated result. No reusable operation-slot pool is implied.

This is process-local only: no durable/restart deduplication, crash reconciliation,
rollback protection, crypto, secure erasure or swap/crash-dump exclusion claims.
Transferred copies are outside broker deletion control. Composition owns the
exclusive-use Store and its Close lifecycle; it must detach attachments before
closing it. This core does not establish local-component or native acceptance.

## Offline verification

From `source/computeruse`:

```sh
GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local go test -race ./internal/broker ./authorization ./payloads -count=1 -timeout=60s
GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local go vet ./internal/broker ./authorization ./payloads
```

Tests exercise concurrent duplicates, lost responses/ACKs, expiry and permanent
fences, denial/stale generations, authority changes, detach before/during dispatch,
client isolation, capacity refusal, backend failure, redaction and cancellation.
No test opens a listener, installs software or performs a live desktop action.

Review regressions also cover shared-authority stored and in-flight invalidation,
all-or-nothing invalid batches, foreign-core capabilities, exact-deadline expiry
with callbacks withheld, active cleanup/stale callbacks, pointer/value redaction,
and publication-capacity failure with buffer clearing and a permanent fence.
