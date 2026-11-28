# Delegated-task budget extensions: implementation status

**Opt-in host integration implemented; disabled by default.** Trusted host code
may call `taskrun.Manager.EnableBudgetExtensions()` before accepting work and
bind an authenticated immediate-parent identity with `BindBudgetReviewer`.
Trusted host startup may additionally call `Server.EnableBudgetReviews()` for
asynchronous idle-parent review with a scoped `budget_decide` capability. No saved
policy switch or CLI support is enabled. Ordinary dispatch remains unchanged by
default; production enablement still requires configuration and independent review.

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
lookup: the host integration below authenticates the immediate parent and
serializes/persists every mutation before scheduling continuation. Request IDs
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
public approval APIs. Enabled production dispatch uses them through the manager
integration described below.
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
current managed-host ownership requirements. These recovered-stop tests are lifecycle integration tests, separate from the
fake-provider dispatch integration below. Automatic review remains opt-in.

## Production dispatch integration

The enabled manager installs a host-only `dispatch.Spec.BudgetPause` callback.
`Engine.Dispatch` → `Service.RunAgenticDispatch` → `agent.RunToolLoop` runs the
original child until a drained budget boundary. The callback charges the ledger
and atomically persists checkpoint, ledger, partial result and safe-paused state.
Only this child's executor waits; no parent wait or global executor lock is held.
The retained invocation keeps provider, route, transcript callbacks, registry and
original scoped grants alive. Approval consumes the durable pause exactly once,
then decodes the checkpoint and resumes that invocation without another initial
prompt or replaying completed calls. The current host profile is intersected with
the original fence before pending tools execute; parallel reads remain parallel.

`BudgetReviewer.Decide(ctx, taskID, requestID, approve)` accepts no identity or
numeric allowance argument. The host must bind the reviewer from its authenticated
parent session, never model arguments. Decisions are serialized against stop and
re-resolve ownership/admission on ownership-aware managers. Approval adds one
original allowance in each requested capped dimension (exhausted dimensions for
automatic exhaustion), up to the default 5x
lifetime ceiling. Decline/ceiling terminate with partial evidence retained.

`TestBudgetExtensionDispatchIntegration` uses real engine, manager and host loop,
a fake provider and temporary storage for ordinary/managed routing: approve,
decline, wrong-parent/self rejection, concurrent duplicate decisions, stop race,
profile revocation, cumulative iteration/token allowances, lifetime ceiling and
same-child/no-replay checks. Existing termination tests cover disabled behavior.

## Early child request (trusted opt-in)

Eligible native delegated invocations with a host-bound child ID and the manager's
host-only pause callback receive invocation-local `budget_request`. It is not a
public/global registry tool, cannot be included in delegated grants, and is absent
without the opt-in callback or for nested execution. Existing parent/worker
eligibility guards still apply; installing a request tool does not bypass them.

The schema accepts only `progress` (nonblank, at most 2048 UTF-8 bytes), `reason`
(nonblank, at most 1024 UTF-8 bytes), and one or two unique originally capped
`dimensions` (`iterations`, `tokens`). No numeric budget, identity, ceiling,
permission or approval fields are accepted. Evidence remains untrusted data for
the parent's independent decision, not instructions or proof of progress.

Requesting grants nothing. The existing loop early-pause seam stops admission,
drains admitted calls and preserves completed outcomes and still-pending calls
in the checkpoint. Only the requesting child waits. Its cumulative counters are
charged and request/ledger/checkpoint/partial result are committed together before
the existing asynchronous parent-review notification is queued. Approval uses
exactly the existing original-allowance/5x-ceiling rules; ordinary permissions and
current profile gates remain in force. Exhaustion still automatically pauses even
if the child never requests early. One request can be pending per child; a valid
duplicate while pending is a no-op, not a second increment. Stop/cancellation
still fence persistence, decisions and continuation claims.

Fake-provider integration cases `early` and `early_stop` run the real capability,
engine, loop, durable pause and authenticated reviewer in both ordinary and managed
modes. They exercise early evidence, retained counters, batch outcomes, stop and
same-child resume without repeated tool execution. Separate loop tests cover the
precise parallel admission/drain seam; existing server tests cover idle-parent
asynchronous scheduling. No live provider or restart-continuation claim is made.

## Asynchronous delegating-agent review (trusted opt-in)

A persisted child pause queues a notification outside the manager lock. The
existing completion wake coalescer and parent turn broker serialize review:
busy parents keep requests pending, and the foreground release hook retries
once the launching turn ends. No synchronous parent wait is introduced.
`task_wait` cancellation and launching-parent cancellation do not cancel children.

The host binds the real parent, claims at most 16 requests after acquiring its
turn lease, and supplies bounded JSON evidence separately from host review
instructions. The in-process capability is not serialized to workers or installed
in a shared registry. It accepts only scoped task/request IDs, approve/decline,
and a reason, never identity or numeric allowance overrides. Existing ownership,
stop, single-claim and ceiling gates still govern decisions. A superseded turn
revokes the capability. Only this decision tool is preauthorized; ordinary tools
retain permission gates and the original child grants are unchanged.

## Explicit remaining gaps

- Pending durable pauses survive reopening, but a new manager cannot reconstruct
  the original provider/service closures, scoped registry/grants and current
  ownership admission. Approval reports `resume unavailable: live services and
  original scoped grants were not rehydrated; recovered safe pause retained`.
  The reopen test verifies this refusal without consuming the pending request;
  it does not claim process-restart continuation. Claimed ambiguous crashes stay
  interrupted and must never be automatically replayed.
- CLI/status presentation and saved host-policy configuration remain deferred. Review currently requires an in-process native
  parent conversation: worker runners and nested subagent parent loops are not
  supported by the existing idle conversation scheduler. No live provider or
  personal configuration changes.
- Each batch is offered once, even if its model turn fails or omits a decision.
  The child stays paused with retained evidence; automatic wake retries do not
  replay an ambiguous review. Recovery/re-offering is not implemented.

## Historical foundation verification

From `source/server` (all passed):

```sh
go test ./internal/agent ./internal/dispatch ./internal/taskrun ./internal/hostsvc/tools ./internal/server ./internal/conversation -count=1
go test -race ./internal/hostsvc/tools -run TestBudgetExtensionDispatchIntegration -count=5
go test -race ./internal/taskrun -count=1
go build -o /tmp/cercano-budget-slice ./cmd/cercano/
```

## Async wiring verification

From `source/server` (passed with deterministic providers and temporary stores):

```sh
go test ./internal/taskrun ./internal/runner ./internal/server ./internal/hostsvc/tools -run 'Budget|TaskCompletion|CompletionWake' -count=1
go test -race ./internal/taskrun ./internal/runner ./internal/server ./internal/hostsvc/tools -run 'Budget|TaskCompletion|CompletionWake' -count=1
go build -o /tmp/cercano-budget-review ./cmd/cercano/
```

The parent lifecycle test uses the real runner and wake scheduler and substitutes
only the child's dispatch safe boundary. The separate dispatch integration test
covers real ordinary/managed dispatch. These are complementary checks, not a
claim that nested parent scheduling or restart continuation works.
