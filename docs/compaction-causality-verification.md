# Bounded compaction failure provenance

## Scope and predictions

Unresolved ticket diagnostics previously retained a generic reason and scheduler reporter location, not the failing compaction phase. Transition eviction and asynchronous writer loss are independent: neither can reconstruct absent per-ticket provenance. This explains a reproducible instrumentation gap, **not** the historical Computer Use incident's underlying failures.

Expected fault outcomes (before probes): inference-only cancellation and proven pre-SQL refusal complete normally; SQLite statement failure and committed save with injected lost acknowledgement retain uncertainty. Unknown and joined callback failures remain fail-closed. A real commit observed by the test does not authorize telemetry to report acknowledgement.

The deterministic baseline provenance probe failed for `reported_write`, `partial_save_error`, `validation`, and `read_error`: snapshots lacked `FirstFailure`, and the latter three shared `execution_failed`. Raw local probe output is in `source/server/.causality-evidence/red.log` (not committed).

## Implementation

Each ticket retains an immutable first failure (UTC timestamp, closed phase/category/mutation enums, optional bounded internal auxiliary operation ID). Original owner and epoch remain unchanged. The recorder is propagated through the existing scheduling context, compaction branches, and hostsvc persistence reporting. Recording evidence does not change admission or completion decisions. Mutation describes the failing operation, not every write in the pass; unknown classifications never imply success. IDs are captured only from actual compaction attribution, not fabricated at the scheduler.

Snapshots reuse the existing failure writer's nonblocking atomic counters. Writer losses are host-wide and include non-diagnostic events; pending means queued/in-flight, not delivered or durable. Ring evictions and ticket omissions remain separately reported. No new durable telemetry store or sink wait was added.

## Verification

- Baseline red probe: missing per-ticket provenance for distinct failure phases.
- Green real-SQLite matrix: inference cancellation/provider failure, explicit pre-SQL refusal after partial inference, SQLite trigger abort, ownership refusal, committed save with injected acknowledgement loss, unknown callback and joined failures. Tests assert durable state independently of uncertainty telemetry and assert safe cases permit owner closure.
- Auxiliary identity tests: actual `usage.ForOperation` identity survives in failure evidence when a sink exists; no identity is invented when absent.
- Stalled sink prediction/test: 40 events = one in-flight + 32 queued + seven lost; transition ring evicts eight and ticket inventory omits eight. Snapshot remains responsive, retains the oldest blocked ticket's original first cause and owner, and reports exact independent loss counts.
- Privacy/immutability tests: malformed phase/category/mutation/ID data is sanitized; repeated failure and reconciliation cannot overwrite the first cause.
- Focused normal and race tests passed, including prepared registration refusal and terminal-drain resume integration. Final affected-package normal results in the full run all passed.
- Final `go test ./... -count=1` failed only at `internal/worker/TestWorkerAccountingDrainReportsUnstoppedProducer` (`drain exceeded its budget`). Isolated rerun with `-count=3` passed. This is not claimed as a green full-suite run or a proven unrelated defect.
- Final `go build -o bin/cercano ./cmd/cercano/` passed.

Local final outputs: `.causality-evidence/{all-final,race-final,worker-recheck}.log` under `source/server` (not committed). No live DB/config/process changes, restart, push, or landing performed.

## Limits

Snapshots remain bounded and in-memory; omitted tickets are counted, not made durable. Phase detail is only as precise as the actual reporting boundary (e.g. save attempt, not an invented SQLite commit subphase). Writer counters are aggregate and not an atomic delivery receipt. Tests establish controlled failure behavior, not historical ticket causality or production deployment.

## Constructor/attachment review correction (2026-11-28)

Independent review identified a real composition gap at baseline
`28c2f0d3ff15cda6e6dd6c4737f5949d5517b97f`: the lifecycle-only constructor
had no writer, skipped the delivery reader, and its observer captured the
lifecycle-only shell. Transferring its lifecycle did not transfer diagnostic
ownership to the final server. The earlier manually wired broker tests did not
establish constructor integration.

Both `newPreparedServerWithLifecycle` and `AttachGenerationLifecycle` now install
both diagnostic paths on the final service graph immediately after attaching the
lifecycle. The observer captures that server, and the reader uses its existing
writer. The lifecycle-only constructor retains absent-logger behavior. Inspected
production assignments show these are the only lifecycle transfers; the ordinary
composition root in `cmd/cercano/main.go` attaches after constructing the server
writer, and `NewPreparedDurableServer` delegates to `NewPreparedServer`. There is
no production late writer assignment. No ownership, admission, persistence, or
sink-wait policy changed.

Evidence from this correction (local logs under `source/server/.causality-evidence`,
not committed):

- **Red before edits:** actual ordinary attachment and prepared constructor both
  failed to deliver uncertainty events; the stalled-sink attachment also failed
  (`attachment-red.log`). A subsequent baseline replay of the complete tests
  additionally showed `Available:false`, zero pending and zero loss in both
  real file-backed FIFO constructor paths (`attachment-red-complete.log`).
- **Green:** constructor regressions passed normal and race, each `-count=10`
  (`attachment-green.log`, `attachment-race.log`). Both constructors emit the
  uncertainty event, expose real writer loss, and preserve unavailable/zero
  counters when opening the logger fails.
- **Deterministic stalled delivery:** on Darwin/Linux, a prefilled FIFO stalls
  each constructor's actual file-backed writer without replacing it or manually
  wiring the broker. Under the lifecycle lock, 100 uncertainty events return
  promptly; 32–33 remain pending and the rest are actual queue overflow losses.
  The exact 32/33 split depends on whether the consumer has dequeued its first
  record; pending plus lost is exactly 100. Snapshot counts match the actual
  writer, and the uncertainty event arrives after draining the FIFO. A separate
  barrier-sink ordinary-attachment test establishes exactly 33 pending/seven
  lost out of 40 and retains the first cause and original owner.
- Full affected-package normal tests (broker, compactiongen, hostsvc/persistence,
  failurelog, server) passed (`attachment-affected.log`). Full race tests of the
  four supporting packages and the full server package passed
  (`attachment-packages-race.log`, `attachment-server-race.log`). An earlier
  selected race run also passed but selected no compactiongen tests; the later
  unfiltered run covers that gap (`attachment-affected-race.log`).
- `go test ./... -count=1` passed in this correction (`attachment-all.log`).
  This does **not** erase or explain the prior recorded worker timing failure;
  its historical failure and isolated three-run pass above remain valid evidence.
- Final `go build -o bin/cercano ./cmd/cercano/` passed
  (`attachment-build.log`). No live changes, restart, landing, or push occurred.

FIFO regressions are compiled on Darwin/Linux only; this execution was on Darwin.
Telemetry remains bounded, best-effort and host-wide. These results establish
constructor wiring and controlled queue behavior, not historical incident causes
or a guarantee of durable delivery.

## Fixture teardown review correction (2026-11-28)

Baseline: `2ab52166ca24b2c9b7c0cfaa41bdad781c05e432`. Production constructor
wiring was already correct. The remaining gap was test ownership: releasing a
barrier or draining pending records did not join the delivery worker, and a
producer timeout could return without joining the producer before store/FD cleanup.

Before editing implementation, `TestDiagnosticCompletionBarriers` deterministically
characterized both missing guarantees: `Writer.Close` returned while `Write` was
held at a barrier; after releasing Write, pending reached zero while sink Close
was held at a second barrier. The probe passed by asserting these existing
semantics (`cleanup-probe.log`), rather than manufacturing a failing test. Thus
this correction has characterization-before/green-after evidence, not a claimed
red test failure. The committed regression additionally observes worker completion.

A minimal observational `Writer.DiagnosticDeliveryDone` channel is created with
the lazy worker and closed by its final defer, **after sink Close returns**. It is
nil when no worker has started. This seam is necessary because server-package
fixtures cannot observe a private worker's return, and neither a sink Write
receipt nor pending==0 proves it. It adds no wait, cancellation, queue behavior,
or shutdown policy change. Production `Server.Shutdown` and `Writer.Close` remain
nonjoining for active diagnostic delivery; a permanently stalled sink can still
retain its worker. No admission/ownership/diagnostic policy was changed.

Fixture cleanup now releases barriers (or starts a FIFO drainer), joins explicit
producer-done channels, requests writer closure, observes delivery completion
with a three-second bound, and joins the FIFO drainer before closing the FD.
Server cleanup then shuts down the server and observes delivery completion before
closing owners/store. Ordinary file constructor tests also observe completion
after shutdown. Early returns exercise both a stalled sink without a producer and
a producer held until cleanup; both real FIFO constructor paths also return with
a gated producer before consuming its result. These simulate early-Fatal/timeout
control flow without deliberately failing committed tests. Existing exact
33-pending/seven-lost, FIFO conservation, first-cause/owner, constructor and
absent-logger assertions remain intact; privacy assertions elsewhere are unchanged.

Verification on Darwin (each command explicitly reported **exit code 0**):

- Focused server diagnostic and failurelog completion tests, normal `-count=20`
  and race `-count=20`: `cleanup-focused.log`, `cleanup-focused-race.log`.
- Entire failurelog and server packages, normal and race `-count=1`:
  `cleanup-related.log`, `cleanup-related-race.log`.
- `go test ./... -count=1`: `cleanup-all.log`.
- `go build -o bin/cercano ./cmd/cercano/`: `cleanup-build.log`; build success
  is established by captured exit code, not by its empty log. Full-suite/build
  exit codes are also saved in `cleanup-exits.log`.

All logs remain in untracked `source/server/.causality-evidence`; no evidence
files are checkpointed. The prior worker timing failure remains **unexplained**;
this passing suite does not erase it. FIFO coverage is Darwin/Linux-only and was
not executed on Linux. Bounded cleanup reports a test error if a future regression
prevents completion; it cannot forcibly terminate arbitrary stuck Go code. The
completion channel is a termination observation, not proof of delivery/durability
(Close may discard queued records). No live changes, restart, push or landing.
