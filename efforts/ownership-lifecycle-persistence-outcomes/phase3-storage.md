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

`TestSQLiteBoundaryRollback` rejects the timestamp update after the turn insert. SQLite `RAISE(ABORT)` leaves a transaction for the explicit rollback to acknowledge; `RAISE(ROLLBACK)` ends it inside SQLite, so the actual subsequent rollback fails. A separate read-only connection finds zero turns and an unchanged conversation timestamp in **both** cases. Both return the timestamp error, but only the first supplies rollback evidence. `TestAppendLateStatementAbortDurableBaseline` separately checks the durable state and a fault-free append.

`TestSQLiteBoundaryCompaction` cancels before entry (exact `*CompactionWriteRefused`) and after the save statement, just before real `Commit` (unknown, `*MutationError` wrapping the actual commit error). It then commits a real save and substitutes a joined error for the acknowledgement. The wrapper retains that same error, including the nested refusal; the outcome is unknown even though an independent read-only connection sees `frozen_through=41`. Finally a separately acknowledged save followed by a rejected usage insert leaves the required usage write pending. No aggregate success is inferred.

`TestSQLiteBoundaryStandalone` checks pre-entry cancellation without coexistence retains the legacy mutation-error wrapper; it also checks fresh rollover, rollover collision, collapse and repeated empty collapse. Existing persistence adapter tests exercise exact vs wrapped/joined refusal and missing evidence. Error matching is for callers; it does not upgrade storage evidence.

Coverage added after `7a8d847f` (direct calls to the SQLite result methods):

* `TestSQLiteBoundaryTask` checks insertion, repeated start, successful and rejected pause/claim and wake CAS, notification pre-entry cancellation and handling. Finishing a safe-paused task as completed returns neither finish flag and unknown evidence; the applied finish and the correctly fenced already-terminal read return distinct proofs. A lost no-op acknowledgement withholds both flags. Wrong parent and released owner after reacquisition are not entered. Readback preserves the first terminal status/result and handled/claimed flags.
* `TestSQLiteBoundaryVisibility` distinguishes a fresh child insert from conflict-ignore, ancestor dismiss/open from a kind-filter miss, relationship/ownership refusal from a trigger-aborted visibility write.
* `TestSQLiteBoundaryCallbacks` checks per-call evidence for generated vs user title, recap, work directory, turn usage, route lookup/set/delete, autonomy create/update/missing lookup, duplicate dispatch, append, prune counts, turn and conversation deletes. A repeat delete or an exhausted prune has unknown evidence, not task-style no-op proof. These tests call the storage methods, not registered producer callbacks; they are not a failure matrix for every method or every store mode.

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

Post-`7a8d847f` verification, from repository root, Go 1.26.3 darwin/arm64:

```sh
cd source/server
go test ./internal/conversation ./internal/hostsvc/persistence ./internal/broker -count=1
go test -race ./internal/conversation ./internal/hostsvc/persistence ./internal/broker -run 'Test(SQLiteBoundary|AppendLateStatement|NoopProof|MutationFailure|StorageResult|WritePolicy|Legacy.*Result|OperationScope|DeadOwnerUncertainCommit)' -count=10
```

Both exited 0 in all three packages (conversation: 6.811s normal, 22.553s race; persistence: 0.953s, 1.864s; broker: 1.181s, 2.336s). These are local package tests, not an end-to-end host release/resume test or a repository-wide race run. Only disposable fixtures; no live host/store, schema migration change, or authority change.

## Phase 3 closeout audit (base `ff8b578497bb`)

| Plan item | Evidence and scope |
| --- | --- |
| Entry through commit | The direct-mutation inventory above separates application DML from temporary fence setup, maintenance, and authority/recovery. Standalone autocommit has no explicit rollback acknowledgement. `TestSQLiteBoundaryConditionalStatements` checks a standalone statement error stays unknown. |
| Pre-entry distinctions | `SetChatRouteResult` does its initial lookup before DML; `FinishTaskResult` and safe pause validate JSON before entry. Turn block encoding is upstream: `persistence.go` returns on marshal failure before calling Append. No SQLite result is fabricated for it. Legacy adapters recognize exact, boundary-matched refusals only. |
| Fenced no-op | `FinishTaskResult` plus `TestSQLiteBoundaryTask`: validate ownership, distinguish rejected from terminal, commit before returning a terminal proof. No change to the fence or epoch checks. |
| Multiple writes | The save/usage fixture preserves two separate results. Within one transaction, `TestSQLiteBoundaryPartialTransaction` reproduced two false committed results on the base: an inserted turn without its timestamp and a rollover conversation without its seed. Both now return unknown with the original nil error. `TestSQLiteBoundaryConditionalStatements` also checks a skipped eligible title, a skipped precursor route copy, and a collapse leaving a turn. Conditional predicates are checked **inside** the transaction; a later commit failure still withholds proof. |
| Unproven rollback/commit | `abortMutation`, `commitMutation` and the rollback and compaction fixtures above. No post-commit reconciliation. |
| Negative controls | SQLite ABORT vs ROLLBACK, lost acknowledgement after a real commit, separate rejected usage, `TestLegacyWriteResult` and `TestLegacyTaskFinishResult` (unknown adapter evidence is not success). |
| Cancellation | Pre-canceled and just-before-commit contexts; no timing claim about the middle of a driver call. |
| Verification | Re-ran both commands in Verification on the final code: normal 6.743s / 0.889s / 1.109s; focused race ×10 22.112s / 1.557s / 2.004s (conversation / persistence / broker), all exit 0. The new triggers run only in memory; no production DDL, live state or process interaction. |

These results cover storage evidence, not producer adoption. Error-only wrappers retain prior behavior (including nil after a successful SQL statement that did not fulfill the operation). No callback lifecycle, retry decision, external adapter implementation, or end-to-end release/resume is certified here.
