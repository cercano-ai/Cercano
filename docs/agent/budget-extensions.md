# Delegated-task budget extensions: implementation status

**Opt-in host integration implemented; disabled by default.** Enable in saved
host YAML before startup (ordinary server or prepared production):

```yaml
execution_mode: in_process
delegation:
  extensions:
    enabled: true
    lifetime_multiplier: 5
```

Omitted/zero `lifetime_multiplier` means exactly **5**; positive integers are
accepted subject to overflow validation. Negative values are rejected. The host
freezes ceilings when creating a ledger; later config changes do not rewrite
existing ledgers. Each approval adds exactly one original allowance, capped by
that frozen ceiling. No model-supplied amounts or multipliers are accepted.
Disabled/omitted `enabled` preserves ordinary exhaustion behavior. Explicit
startup enablement with a worker runner fails with an actionable configuration
error: choose `in_process` or disable extensions. Nested parent loops remain
ineligible and exhaust normally; enabling never bypasses eligibility.

The standalone `cmd/agent` entry point does not install a dispatch engine/task
manager. Explicit `delegation.extensions.enabled: true` therefore fails startup
with `task manager unavailable`, even with `execution_mode: in_process`. Disable
extensions there, or use `cmd/cercano` with a supported in-process dispatch engine.
Disabled/omitted enablement remains supported by the standalone agent.

Trusted integrations must use `Server.EnableBudgetReviews()` (or saved-policy
`ConfigureBudgetReviews`) after installing their runner, not manager-only setup,
to install notification and persisted-pause recovery as well as review tools.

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
asynchronous scheduling. These early-request cases do not exercise restart;
restart coverage is described below. No live provider is used.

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

## Safe-pause restart continuation (trusted opt-in)

Committed pauses now include a version-1 host-authored `dispatch.ExecutionDescriptor`
with task/parent/child identity, task and cwd, original resolved allowances,
read-only restriction, original tool grants and permission classes, route provenance
and loop system configuration. The existing envelope retains the exact loop checkpoint,
cumulative ledger and partial result atomically. No provider, callback, context or
credential is serialized. Descriptor digests detect corruption, not authentication:
these internal records must remain in the trusted host store, never model input.

`Manager.RecoverBudgetPauses(ctx, parent)` validates identity, allowances, descriptor
and checkpoint and installs review waiters only for persisted `safe_paused` rows.
`Server.EnableBudgetReviews()` discovers these rows under current host admission
and native-parent eligibility. Review recovery is idempotent in a host lifetime.
Approval atomically claims the exact envelope once before invoking the ordinary
`Engine.Dispatch` / `Service.RunAgenticDispatch` constructors with a host-only
`RestartContinuation`. This resumes the same child/checkpoint without a fresh user
turn or replaying completed calls. Original cumulative counters and 5x ceiling remain.

Current route must match the trusted original route. Original tools must still be
installed with matching permission classes; otherwise reconstruction fails closed.
Live host permissions are intersected with the original grant fence before tools
execute. Foreground permission callbacks are never restored. Invalid/unknown
versions retain partial evidence and report resume unavailable. Only safe-paused
rows qualify: running/claimed/ambiguous executions reconcile to interrupted and
are never replayed. Durable stops invalidate future claims before and after reopen.

Fake-provider `TestBudgetExtensionDispatchIntegration` ordinary/managed `reopen*`
cases close the manager and temporary SQLite store, reopen/reconstruct services,
claim pending parent review, approve and resume the same child. They cover pending
tool execution once, completed calls not replayed, restrictive permission changes,
stops before/after reopen, duplicate recovery/review, corrupt/unknown descriptors,
crash after claim and cumulative allowances/counters. No live provider or real
server restart is exercised.

`TestBudgetReviewServerRecoveryDiscovery` additionally closes the first server's
task manager and joins its wake workers before closing the temporary store. A new
server reopens that store and calls the actual `EnableBudgetReviews` startup path.
The fake provider and review runner establish discovery without pre-approval
execution, asynchronous approval, same-child completion and no repeated read.
This is deterministic in-process server reconstruction, not a process restart.

## Explicit remaining gaps

- Default stays disabled; CLI/status presentation is maintained separately.
- Review requires an in-process native parent: worker runners and nested subagent
  parent loops remain unsupported; routing has not been broadened.
- Each claimed batch gets one scoped review attempt. After the runner joins,
  only still-pending exact request IDs from that batch are finalized as
  `review_undecided`, retaining partial evidence. Provider failure, cancellation,
  or success without a decision is not an explicit parent decline. Already
  decided/stopped/replaced requests are skipped. Cleanup admission is bounded
  to five seconds and detached from review cancellation; ownership, stop, and
  durable claim fences still apply. There is no automatic approval or retry.
- Recovery may discover unclaimed persisted pauses in a new host. Ambiguous
  claimed work is never replayed. Storage/admission/ownership failure can prevent
  finalization; inspect durable task evidence and stop or launch a new task rather
  than assuming the paused work resumed. This is not a watchdog/retry mechanism.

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
claim that nested parent scheduling works. Restart continuation now has the
separate deterministic coverage described above; production configuration and
default enablement are still absent.

## Fresh restart-continuation verification

See [bounded command/output artifact](verification/budget-restart-20261127.txt).
The first broad targeted race run exposed a test shutdown bug (`SQLITE_BUSY` on
reopen): cancelling wake workers without joining them left database work active.
The recovery test now uses the server's joining shutdown path before store close.
The artifact retains the failure as well as post-fix results. Historical logs above
are not evidence for the restart changes.
