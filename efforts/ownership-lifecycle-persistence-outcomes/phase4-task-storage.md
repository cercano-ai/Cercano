# Task acceptance and terminal storage

Storage evidence answers whether a write took effect, not whether the manager returned a handle, started execution, or delivered completion. A committed insert with an ordinary error leaves an unmet acceptance handoff. An applied or verified already-terminal finish with an ordinary error leaves an unmet callback. The admitted scope records the affirmative write and retains the failed join; callers still see the original error. No task or callback is replayed. Contradictory typed replies remain unknown. A proven insert rollback can drain without a foreground wrapper adding another unknown write; it still trips the write-failure gate. A required terminal rollback cannot drain.

An error-only insert adapter cannot distinguish rollback from commit then error; on admitted work the legacy ticket remains busy. An outcome-only executor finish requires exactly one terminal bit and no error. Legacy inactive Stop still uses its bool/error contract. Unowned managers have no admission ticket. There is no new release, recovery or reconciliation mechanism for retained obligations.

## Verification

Base `1545cbf0dc03895773f1efc53688dba1293bc70c`, with existing in-progress task storage changes. All fixtures used test-owned memory or disposable SQLite, including ownership capabilities; no deployment or live state. From `source/server`, run each command both normally and with `-race`:

- Red, before changing production code: `go test ./internal/{taskrun,server} -run '^(TestContradictoryTaskStorageRetainsObligation|TestPhase4TaskStorageSQLite)$' -count=1 -timeout=90s` (exit 1 both ways). Lost tickets on affirmative replies plus error and legacy insert after commit; both legacy finish bits triggered a callback and sibling wake; a proven rollback registered a second foreground write.
- Green: `go test ./internal/taskrun -count=1 -timeout=120s` and `go test ./internal/server -run '^(TestPhase4TaskStorageSQLite|TestWorkerPersistenceTerminalDrain)$' -count=1 -timeout=90s` (exit 0 each, normal and race). Includes changing the disposable durable epoch between an inactive Stop's read and update: the task stayed accepted, the original ticket retained its required write, and no callback fired. The duplicate-terminal inactive Stop case separately checks the callback lifetime.

## Contradictory typed replies: follow-up

On base `36a81628e`, the retained code already normalized a fresh insert's no-op and inconsistent finish evidence to unknown before `attempt.Record`, preserving the original error. No further production change was needed. The custom-store regression now observes exactly one injected typed reply and snapshots the scope at the storage boundary: one write is registered and unreported before that reply; after rejection it is the sole unknown write in the sealed scope, and owner close is busy. A valid evidence pair with an ordinary error instead settles the write and retains a failed handoff.

In a disposable negative control, bypassing normalization and allowing nonexclusive finish bits reproduced the defect. Fresh-insert no-op, neither-bit committed, and already-terminal committed replies removed the registered write and let owner close succeed despite rejection. Both bits plus committed also removed the write and incorrectly fired the completion callback and sibling wake (in inactive Stop and executor completion). With the retained normalization, the same tests pass, including error identity (`errors.Is`) and suppression of completion effects.

With `GOWORK=off`, in a disposable `git archive 36a81628e` copy plus this test file, the full `internal/taskrun` package and ten focused server tests passed at `-count=1` and `-race -count=3`. Server coverage included SQLite task storage and completion wake, reload ordering and durable reload, completion coalescing and admission, shutdown callback joins, and terminal persistence drain. The negative control (fresh-insert normalization disabled, nonexclusive finish bits, contradiction branch disabled) failed all 12 typed contradiction subtests on the same base.

Focused package and adapter verification only, not the full server or repository suite. Failure injection at adapter boundaries models atypical affirmative/error replies; it does not establish the frequency of such replies in production. No reconciliation or replay was tested or added.
