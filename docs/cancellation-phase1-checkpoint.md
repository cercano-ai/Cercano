# Cancellation phase 1 — descendant join slice

This is a partial checkpoint, not completion of the approved phase. Historical dirty source/phase is unknown; no causation is inferred from the four incident tickets. No landing or push; parent independent review remains required.

## Confirmed reproduction

Red checkpoint: `0ed9b5ca5025eb7b2635f35729d1898ffc7f41de` (see git log for authoritative full hash).

From `source/server`:

```
go test ./internal/server -run '^TestPreparedAuxiliaryJoinOutcome$' -count=1
```

Before the fix this exited 1. Four cases retained child ownership and blocked parent release: compaction canceled inference, ordinary provider failure, pending cancellation; recap pending cancellation. Recap canceled inference and ordinary provider failure were passing controls. All cases assert zero attempted auxiliary mutations and zero final callbacks. Inference cases hold the provider behind a channel barrier and verify the parent cannot release until it returns. Actual ownership/scheduling/descendant completion use the disposable SQLite fixture; only auxiliary reads and writes are fixture hooks.

## Decision

Decision: how should descendant joins consume auxiliary outcomes without discarding execution diagnostics?

| Axis | Separate JoinErr completion provenance | Move safe execution errors to Warning |
|---|---|---|
| Cost | Two producer finalizers/structs, two scheduling consumers, regression assertions | Two producer classifiers plus error-consuming callers/tests |
| Risk | Incorrect finalizer ordering could release early; Done and callback barrier tests cover ordering | Missing a safe branch leaves false blockers; changing Err may hide diagnostics |
| Reward | Preserves Err; uses existing ticket completion adjudication | Matches recap inference Warning convention |
| Side effects | One field read after Done; no extra synchronization or dependency | Changes existing Err contract; no extra synchronization or dependency |

Chosen: separate JoinErr derived from ticket.Complete after the producer/callback returns. A failed completion exports the original error plus completion failure; successful completion does not propagate the inference diagnostic into cleanup. No context.Canceled matching, clearing unresolved tickets, or broker policy changes. Strongest counterargument: Warning already models recap inference failure and avoids another field. Preserving established diagnostic semantics and using existing completion provenance outweigh that benefit. Neither option requires a policy change. `capture_decision` was attempted but returned "no active autonomous run"; this file preserves the decision locally.

## Verification

Commands below run from `source/server` after the fix:

- `go test ./internal/server -run 'TestPreparedAuxiliaryJoinOutcome|TestPreparedDispatchJoinsChildFinalCallback' -count=1` — PASS. Includes final callback join and genuine write-failure fence controls.
- `go test -race ./internal/server ./internal/compactiongen ./internal/recap ./internal/hostsvc/persistence ./internal/broker -count=1 -timeout=180s` — PASS. Includes unknown/read/validation outcomes, reported writes, partial-save errors, callback/panic and cleanup controls. Compaction inference-outcome tests additionally assert JoinErr matches fence expectations.
- `go test ./... -count=1 -timeout=180s` — PASS.
- `go build -o bin/cercano ./cmd/cercano/` — PASS; not launched.
- `go test ./test/integration -count=1 -v` — package passes, but BOTH external-provider tests SKIP without INTEGRATION_TEST/SANDBOX_TEST. No claim that those integration scenarios ran. The targeted server tests exercise actual disposable SQLite ownership and real scheduling.

## Explicit remaining work

- Reproduce partial-progress compaction cancellation exactly at SaveCompaction using disposable SQLite or a faithful pre-write/uncertain-commit fault hook. Current partial-save-error tests do not establish whether cancellation at that boundary is a false blocker. No change to compaction persistence classification is included.
- Distinguish canceled refusal before any mutation from uncertain commit; add failing regressions before any additional fix. Preserve all genuine write/cleanup and unknown/unjoined fences.
- Registration refusal is covered only by the existing `TestOwnedRefusedExecutionHasNoEffects` unit test; an actual scheduling + descendant-join registration-race reproduction is still required.
- External-provider integration tests were not enabled. Run only if consistent with the no-live-actions constraint; otherwise record that limitation.
- Parent independent review, then decide on landing separately. Root unrelated state was not modified by this slice.
