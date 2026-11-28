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

## Remaining work at the descendant-join checkpoint (superseded below)

- Reproduce partial-progress compaction cancellation exactly at SaveCompaction using disposable SQLite or a faithful pre-write/uncertain-commit fault hook. Current partial-save-error tests do not establish whether cancellation at that boundary is a false blocker. No change to compaction persistence classification is included.
- Distinguish canceled refusal before any mutation from uncertain commit; add failing regressions before any additional fix. Preserve all genuine write/cleanup and unknown/unjoined fences.
- Registration refusal is covered only by the existing `TestOwnedRefusedExecutionHasNoEffects` unit test; an actual scheduling + descendant-join registration-race reproduction is still required.
- External-provider integration tests were not enabled. Run only if consistent with the no-live-actions constraint; otherwise record that limitation.
- Parent independent review, then decide on landing separately. Root unrelated state was not modified by this slice.


## Recovered save-boundary and scheduling slice

Base: `1aad9fe`. Preserved and completed the partial test edits rather than
resetting them. This completes the two local regression gaps above; it is not
landing approval or external-provider validation.

### Root cause and decision

Partial inference progress survives cancellation of the second summary call:
`Advance` produces a changed candidate and the generator calls `SaveCompaction`
with an already-canceled context. On the base implementation the write returns
`context.Canceled`, leaves SQLite unchanged, but the owned scheduler classifies
that indistinguishably from an uncertain mutation and retains the ticket.

Reproduction against the base production files is saved in
`verification/cancellation-phase1/red-partial-cancel.log` (exit 1). It observes
2 inference calls, 1 save, canceled-at-save=true, prior frozen=1,
candidate frozen=100, durable frozen=1, and a nonnil join/admission blocker.
The original regression was reproduced before implementing the fix; this saved
reproduction repeats it with the completed test and base production files.
Those files were restored to the fix immediately afterward.

Decision: the SQLite store emits `*conversation.CompactionWriteRefused` only
from an explicit context check under its mutex, before `execTarget`. SQL/commit
errors are never marked. The generator accepts only the exact error type, not
`errors.Is(context.Canceled)` or an `errors.As` search through joined errors.
The scheduler exempts this proven refusal only if no independent write failure
was reported. Execution diagnostics remain in `Err`; `JoinErr` reflects safe
completion. No broker policy or unresolved-ticket clearing was added.

Alternative: treat all canceled writes as safe. Rejected because cancellation
can hide committed or uncertain mutations. The typed refusal adds a narrow
store/producer contract and conservative false blockers for wrapped refusals;
that cost is preferable to dropping independent failures from joined trees.
The marker is an internal trusted-store contract, not proof for arbitrary
third-party stores.

### Regression evidence

`green-focused.log` shows the same partial boundary with durable frozen=1 and
nil JoinErr. Additional partial-progress controls preserve fences for:

- a real committed SQLite save followed by `context.Canceled` (durable=100);
- an untyped cancellation with no provenance, even when SQLite stayed unchanged;
- an exact refusal joined with an independent error;
- an independent real ownership/write failure reported during inference.

Existing SQLite trigger abort, ownership refusal, provider failure, and
uncertain acknowledgement controls remain. Full package race coverage retains
unknown/read/validation, unjoined callback, panic, and cleanup controls.

`TestPreparedCompactionRegistrationRefusalRace` uses actual prepared dispatch,
owned scheduling, retained admission, descendant completion, and disposable
SQLite ownership. A context Deadline barrier stops execution after the scheduler
fence check but before generator registration. While blocked, dispatch completion
and parent release cannot finish; fencing then resuming refuses registration.
No inference, usage callback, or mutation occurs; the child releases and parent
release succeeds. No production test hook or sleep-selected race is used (the
short timeout only asserts that joining has not prematurely returned).

### Verification and limits

All commands ran with cwd `source/server`; complete argv, output, and exit codes
are stored under `docs/verification/cancellation-phase1/`:

- `green-focused.log`: targeted SQLite outcomes and registration race, PASS.
- `focused-race.log`: targeted outcomes, registration race, auxiliary joins, and
  final-callback join tests under `-race -count=10`, PASS.
- `packages-race.log`: server, compactiongen, recap, persistence, conversation,
  broker under `-race -count=1 -timeout=180s`, PASS.
- `full-server.log`: `go test ./... -count=1 -timeout=180s`, PASS.
- `build.log`: `go build -o bin/cercano ./cmd/cercano/`, PASS; never launched.
- `integration.log`: integration package PASS but both external-provider tests
  SKIP without INTEGRATION_TEST/SANDBOX_TEST; not enabled under the no-live-actions
  constraint. The targeted regression fixtures exercise real disposable SQLite.

No live database/configuration/process changes, landing, or push. Parent independent
review remains required. Uncertain commit is a controlled post-commit error hook,
not a claim of reproducing an OS/SQLite crash or real network acknowledgement loss.


## Test-only gate reliability follow-up (base 60f7e7b59cf1d6275dd6f0a747d4c90a1b7e748f)

Confirmed `/tmp/cancel-final-race6-repeat.log`: snapshot truncated at 95 tasks
(line 1741); race stacks originate in the two URL config tests' real Ollama
monitors (lines 1859, 1919), conflicting with credential fixture transport
restoration; task-insert diagnostics were read before delivery (line 1939).

Only test fixtures/assertions changed:
- Embed the real Ollama engine, recording monitor context, invocation count,
  interval and threshold without background networking. Keep URL assertions
  and assert the selected model. Production monitor lifetime/shutdown/join
  ownership remains a separate unresolved concern; no health API changed.
- Await diagnostic delivery before both provenance reads and require zero loss;
  preserve drain, ownership, admission, provenance and privacy checks.
- Reproduce deadline truncation using a first-Send barrier held until deadline
  expiry, not sleeps. The successful probe has no stream deadline: cancel only
  at snapshot completion, requiring all 129 tasks and the single cursor-filtered
  progress record, with a separate 30-second harness watchdog. Capture return,
  context error, duration and completion. The Send fixture returns cancellation
  at the marker, modeling transport cancellation deterministically.

An initial focused run exposed a separate production detail: if Send returns nil
at cancellation and a polling tick is already ready, SubscribeTasks can attempt
another store read and return Internal instead of context.Canceled. This follow-up
neither fixes nor claims coverage of that polling/store error-mapping path; it
checks cancellation returned by the completed transport Send instead. Initial
output is preserved in `/tmp/cancel-gate-focused-race10.log`.

Commands from `source/server`, complete output captured (no live service launched):

- `go test -race ./internal/server -run 'TestUpdateConfig_OllamaURL|TestUpdateConfigLocusRefreshesDispatchSnapshot|TestWorkerPersistenceTerminalDrain|TestTaskSubscriptionPaginationCursorAndDismissal' -count=10 -v`
  — PASS, `/tmp/cancel-gate-focused-race10-final.log` (40.383s).
- `go test -race ./internal/server ./internal/compactiongen ./internal/recap ./internal/hostsvc/persistence ./internal/conversation ./internal/broker -count=2`
  — PASS all six packages, `/tmp/cancel-gate-race6-count2.log` (server 246.634s).
- `go test ./... -count=1` — FAIL, `/tmp/cancel-gate-full-suite.log`.
  Server package passes (61.195s); worker package fails only
  `TestSpawnWorkerStartupFailureReapsExactChild/{cancel,exit}` at
  `spawn_unix_internal_test.go:107`: temporary child PID marker not observed
  within the fixture's one-second wait. Not diagnosed or changed in this scope.
- `go build -o bin/cercano ./cmd/cercano/` — PASS,
  `/tmp/cancel-gate-build.log` (empty successful output); binary not launched.

Overall gate is NOT green because of the worker fixture failure. No production
edits, landing, push, or existing-document replacement.
