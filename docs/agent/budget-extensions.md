# Delegated-task budget extensions: implementation status

**Not enabled.** This branch adds an isolated budget ledger and opt-in in-memory
tool-loop continuations with deterministic tests. There is no production extension flow, model capability, saved-policy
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

## Tool-loop continuation foundation

`agent.RunToolLoop(ctx context.Context, in ToolLoopInput) (ToolLoopResult, error)`
now accepts these internal, host-only inputs:

- `Resumable bool`: opt in; ordinary callers retain terminal caps/degradation.
- `Resume *LoopCheckpoint`: opaque, single-owner in-memory continuation.
- `PauseRequested func() bool`: thread-safe, nonblocking early-request seam.

A safe pause returns nil error, `Termination == "budget_pause"`, and
`ToolLoopResult.Pause *LoopCheckpoint`. `CumulativeTokens TokenBudget` and
`CumulativeInputTokens, CumulativeOutputTokens int` include every charged response.
`History`, partial `FinalText`, tool accounting and the opaque checkpoint retain
progress. The checkpoint additionally retains exact pending response/calls,
drained outcomes, error streaks and repetition-detector state. Resume must use
original trusted configuration with live permission gates; allowance fields are
absolute cumulative ceilings approved by the host, not fresh per-resume grants.
No new model/public allowance schema or permission grant is introduced.

Iteration pauses precede the no-tools degradation request. Token crossing keeps
the crossing response and runs its pending calls once through the existing gates
on an authorized continuation, before another provider request. Early pauses
stop admission and drain admitted parallel reads; completed results are retained
without replay. Other tasks and the delegating agent remain independent.

The loop itself is not an in-flight journal and has no taskrun dependency or
single-use enforcement. The internal codec/store foundation below supplies durable
safe-point storage, but production callers must wire those seams before enabling
extensions. Ambiguous in-flight tool crashes remain interrupted.

## Durable safe-pause foundation (internal only)

`agent.EncodeLoopCheckpoint` / `DecodeLoopCheckpoint` use an explicit version-1
value DTO, gob payload and SHA-256 corruption checksum. Raw argument bytes,
provider/reasoning extras, transcript, pending drained outcomes, progress state,
effective context and cumulative counters are retained without history conversion.
Live providers, permission closures and execution services are not serialized.
Unknown formats, corrupt payloads and unsupported opaque concrete types fail
closed. The checksum detects corruption; it is not authentication.

`conversation.SafePauseStore` adds an idempotent additive `pause_json` migration.
A conditional single-row update commits the checkpoint envelope, cumulative ledger
(including pending request), partial result and `safe_paused` lifecycle together.
`taskrun.CommitBudgetPause` and `ClaimBudgetPause` are host-internal seams, not
public approval APIs. They are deliberately not called by production dispatch.
Claims atomically consume the exact pending envelope and persist the approved
ledger plus fresh owner nonce as `running`; only one caller gets continuation
bytes. Subsequent pauses must match that claimed envelope. Pending safe pauses
survive reconciliation; claimed/ambiguous in-flight work remains interrupted,
never replayed. Stop terminalizes either state and prevents further claims or
commits; empty stop results preserve stored partial evidence. An already claimed
runner still requires the existing host cancellation/ownership gate before tools.
No global executor lock, parent wait, permission grant or allowance API is added.

The in-memory loop itself still permits duplicate resumes: callers must use the
store claim before decoding/launching. Store seams trust host callers to supply a
checkpoint from a real safe boundary and matching loop accounting. They do not
authenticate reviewers. Ledger IDs and owner nonces are not approval credentials.

## Production lifecycle wiring: stopping recovered pauses

`taskrun.Manager.Stop` now terminalizes durable nonterminal tasks even when no
in-memory executor exists (including recovered pending pauses and orphaned
claims). It preserves pause partial results, prevents later claims/commits, and
uses the normal terminal completion notification/waiter path exactly once.
Managed hosts must resolve current parent ownership and obtain a persistence
admission ticket; a saved claim nonce alone never authorizes cancellation.
Terminal persistence or completion callback failures retain the existing unresolved
outcome fencing. Closed/fenced managers reject cancellation admission.

Temporary-store tests cover reopen without execution replay, wrong-parent stop,
concurrent duplicate stops, pending/already-claimed/concurrently-claimed pauses,
partial-result preservation, wait visibility, completion notification count, and
current managed-host ownership requirements. These are lifecycle integration
tests, **not** fake-provider request/review/resume tests. No model request tool,
review scheduler, extension configuration, or resume launcher is enabled here.

## Remaining integration and acceptance gaps

- Production safe-point/ledger coupling and authenticated resume scheduling.
- Connect in-memory tool-loop safe points to the ledger and manager/store;
  enforce single-owner continuation and trusted absolute allowance increases.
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
