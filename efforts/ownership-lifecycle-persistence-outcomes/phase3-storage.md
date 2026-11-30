# Phase 3: what SQLite can prove

`75efb84b` and `7705200e` add per-invocation storage results alongside the existing error/value methods. The unit of evidence is a requested mutation, not an entire callback. The evidence does not admit a writer, finish a producer, or change the policy of a pending obligation.

| Boundary observed | Result |
| --- | --- |
| Validation, encoding, initial lookup or capability check fails before the requested DML | Not entered; preserve the method's ordinary error. Temporary capability setup is not application DML. |
| Entered transaction fails, explicit `Rollback` returns nil | Rolled back, with the original statement/operation error. A required write is still pending. |
| Rollback fails, commit reports an error, or standalone `ExecContext` reports an error after entry | Unknown. Neither error classification nor a deferred cleanup supplies an acknowledgement. |
| Positive affected-row evidence and successful commit (or successful standalone autocommit) | Committed. A generic zero-row predicate, conflict-ignore, or unavailable row count is not proof of fulfilment. |
| `FinishTaskResult` reads an already-terminal task for the correct parent and successfully completes the transaction | Authoritative no-op; no result replacement or notification rearming. A failed commit withholds that proof. |

## Disposable controls

`TestSQLiteBoundaryRollback` rejects the timestamp update after the turn insert. SQLite `RAISE(ABORT)` leaves a transaction for the explicit rollback to acknowledge; `RAISE(ROLLBACK)` ends it inside SQLite, so the actual subsequent rollback fails. Both return the timestamp error, but only the first supplies rollback evidence. `TestAppendLateStatementAbortDurableBaseline` separately checks the durable state and a fault-free append.

`TestSQLiteBoundaryCompaction` cancels before entry (exact `*CompactionWriteRefused`) and after the save statement, just before real `Commit` (unknown, `*MutationError` wrapping the actual commit error). It then commits a real save and substitutes a joined error for the acknowledgement. The wrapper retains that same error, including the nested refusal; the outcome is unknown even though an independent read-only connection sees `frozen_through=41`. Finally a separately acknowledged save followed by a rejected usage insert leaves the required usage write pending. No aggregate success is inferred.

`TestSQLiteBoundaryStandalone` checks pre-entry cancellation without coexistence retains the legacy mutation-error wrapper; it also checks fresh rollover, rollover collision, collapse and repeated empty collapse. Existing persistence adapter tests exercise exact vs wrapped/joined refusal and missing evidence. Error matching is for callers; it does not upgrade storage evidence.

Timing limits: cancellation is synchronized at the commit seam, not during an SQLite opcode or disk flush. The rollback control tests a missing active transaction, not disk failure; the lost acknowledgement is per invocation, not a simulated crash or network partition. Independent reads are fixture assertions only, never production reconciliation or a retry decision.

## Direct-mutation inventory

Scope: non-test SQLite conversation store code. From repository root:

```sh
git grep -nE '\.(Exec(Context)?|Commit|execOwned|execTarget|execResolvedTarget)\(' -- 'source/server/internal/conversation/*.go' ':!*_test.go'
git grep -in 'returning' -- 'source/server/internal/conversation/*.go' ':!*_test.go'
```

* **Application DML with evidence:** `ownership_fence.go:execMutation` handles targeted conversation metadata, route, dispatch, autonomy, task, pause/claim, retention and callback statements. `ownership.go:execVisibilityResult` handles the descendant-visibility transaction. `store.go:AppendResult`, `CreateRolledOverResult` and `CollapseConversationResult`, and `tasks.go:FinishTaskResult` account for direct multi-statement transactions. Rollover's route copy and handoff seed are in the fresh conversation transaction. Collapse counts either deletion; an empty repeat is unknown rather than an authoritative no-op.
* **Legacy global write:** `tasks.go:ReconcileTasks` interrupts unfinished tasks through `execOwned` and returns only an error. Forbidden on coexistence stores. Do not count this as a fulfilled per-parent obligation.
* **Authority protocol, no application storage result:** `ownership.go:acquireOwnershipFrom` and `relinquish` change epochs, reservations or receipts. `dead_owner.go:recoverDeadOwner` also updates tasks, pending wakes and autonomy blockers in its recovery transaction; uncertain commit retains locks under its own recovery protocol. `ownership_restore.go:RestoreClaimedHandover` commits a verification transaction, not new application DML. `beginOwned` installs temporary capability/fence state. None grants a generic write proof to a producer.
* **Initialization/maintenance, not operation results:** `store.go` open, schema initialization and content migration; `tasks.go` task initialization/pause migration; `autonomy.go` append-only migration; `coexistence.go` open/prepare/validation; `offline_upgrade.go` offline upgrade. No changes to those protocols or schema here.

This source inventory is not proof of retained admission at every caller. In particular retention, direct session model/route changes and profile writes retain the limits recorded in `producer-inventory.md`. Legacy callers that only receive errors do not thereby consume the SQLite evidence. No producer conversion here.

## Verification

From repository root, Go 1.26.3 darwin/arm64:

```sh
cd source/server
go test ./internal/conversation ./internal/hostsvc/persistence ./internal/broker -count=1
go test -race ./internal/conversation ./internal/hostsvc/persistence ./internal/broker -run 'Test(SQLiteBoundary|AppendLateStatement|NoopProof|MutationFailure|StorageResult|WritePolicy|Legacy.*Result|OperationScope|DeadOwnerUncertainCommit)' -count=10
```

Both passed in all three packages. These are local package tests, not an end-to-end host release/resume test or a repository-wide race run. Only disposable fixtures; no live host/store, schema migration change, or authority change.
