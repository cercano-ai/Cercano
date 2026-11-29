# Proven persistence no-ops verification

Branch: `fix/proven-persistence-noops-20261128`; baseline `80088caf`.

Scope: only a direct `TurnWriteRefused` on user input is benign. That proof is emitted by Append's canceled-context preflight before transaction entry. Later cancellation, SQL errors, commit errors, wrapped/joined errors, assistant output failures, and independent failures remain blockers. Terminal completion accepts an already-terminal result only from the optional outcome API, after live ownership/parent checks and a successful transaction commit. The first terminal result and notification claim remain untouched. Legacy false/nil results remain rejected.

Fresh baseline reproduction used `git archive HEAD` in `/tmp/cercano-noop-red.JUEOJJ`, copying only the two focused regression tests. Command:

```
go test ./internal/taskrun ./internal/hostsvc/persistence -run 'Test(DuplicateTerminalDoesNotBlockRelease|CanceledUserAppendDoesNotReportPersistenceFailure)$' -count=1 -v
```

Both failed as expected: terminal durable status `completed` accompanied unresolved `terminal_transition_rejected` and prevented release; canceled user append reported `context canceled` as a write failure. These demonstrate code paths, not the cause of historical tickets lacking phase/operation evidence. This fresh baseline check occurred after inherited implementation edits; it is not evidence of their chronology.

Green validation on the worktree:

* Focused conversation/taskrun/persistence/server regression command: passed.
* `go test ./... -count=1`: passed, including server and test/integration (108s).
* `go test -race ./internal/conversation ./internal/taskrun ./internal/hostsvc/persistence ./internal/server -count=1`: passed (141s).
* `go build -o bin/cercano ./cmd/cercano/`: passed.

The integrated test covers joined work, terminal drain, durable release and new-owner resume for both no-op paths. Real SQLite trigger tests cover SQL and deferred-FK commit failures. Existing full-package tests additionally exercise unknown failures, callbacks and ownership fences. The turn commit control checks that errors are not falsely classified as preflight; it does not require the legacy Append path to return MutationError. No live database or host configuration was used.

Independent review remains required before landing or pushing. No landing or push performed.
