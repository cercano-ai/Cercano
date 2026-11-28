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
