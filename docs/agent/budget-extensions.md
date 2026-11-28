# Delegated-task budget extensions: implementation status

**Not enabled.** This branch currently adds only an isolated budget ledger and
unit tests. There is no production extension flow, model capability, saved-policy
configuration switch, or CLI support. Existing dispatch budget behavior remains
unchanged. Do not advertise automatic extensions on the strength of these tests.

## Intended approved policy

Budget extensions do not interrupt the user. A child may request more budget
early; the host may also detect exhaustion. The host pauses the same continuation
and sends bounded, untrusted progress evidence to the immediate delegating agent.
Useful eliminations and failing tests count as progress. Approval requires meaningful
progress and a sensible reason for more budget; the child cannot approve itself.

A host-authenticated approval adds one original resolved allowance in each
requested capped dimension. Default lifetime ceilings are five times the original
allowance per dimension. Saved user/host policy owns the ceiling, never model
arguments. Originally unlimited dimensions remain unlimited. Usage remains
cumulative across approval and restart. Decline, ceiling, and stop retain partial
evidence and produce truthful terminal reasons without asking the user.

## Implemented foundation

`source/server/internal/taskrun/budget.go` supplies a versioned JSON-compatible
value with frozen original allowances and ceilings, cumulative counters, one
pending request, monotonic request IDs, and single-use decision receipts. It
bounds evidence to 4096 bytes and retains request evidence on decline, stop,
and ceiling. Identical duplicate decisions do not increment allowances again;
stop invalidates pending decisions and receipts. Overflowing/negative charges
are rejected without partially mutating counters.

This value is **not** an authorization boundary, concurrency manager, durable
store, or executable continuation. `Decide` intentionally performs no identity
lookup: a future host integration must authenticate the immediate parent and
serialize/persist every mutation before scheduling continuation. Request IDs
are ledger-local, not globally unique authorization tokens. JSON round-trip
tests do not establish host restart persistence or side-effect safety.

## Remaining integration and acceptance gaps

- Atomic task/ledger/continuation persistence and restart recovery.
- Tool-loop safe points retaining messages, completed tool outcomes, pending
  calls, partial results, and cumulative accounting; no prompt replay.
- Child request and host exhaustion wiring, with the same task identity and no
  fresh-task allowance-reset path.
- Bound-host parent authentication; wrong-parent/self-approval rejection;
  concurrent duplicate approval and stop/resume race handling.
- Scoped idle-parent review scheduling and bounded untrusted evidence delivery,
  without increasing tools/permissions or changing other confirmation gates.
- Saved host-policy configuration and production dependency wiring.
- Model schemas, task status/wait/inspect and CLI compatibility audit.
- Deterministic fake-provider request/review/resume integration tests covering
  idle parents, actual restarts, cancellation independence, and no tool replay.

## Verification of the foundation

From `source/server`:

```sh
go test -race ./internal/taskrun -count=1
```

Passed during this work (`ok cercano/source/server/internal/taskrun 4.756s`).
This exercises the existing task manager tests plus the new isolated ledger tests;
it is not end-to-end validation of the approved flow.
