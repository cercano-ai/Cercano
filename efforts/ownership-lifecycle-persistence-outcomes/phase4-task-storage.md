# Task acceptance and terminal storage

Storage evidence answers whether a write took effect, not whether the manager returned a handle, started execution, or delivered completion. A committed insert with an ordinary error leaves an unmet acceptance handoff. An applied or verified already-terminal finish with an ordinary error leaves an unmet callback. The admitted scope records the affirmative write and retains the failed join; callers still see the original error. No task or callback is replayed. Contradictory typed replies remain unknown. A proven insert rollback can drain without a foreground wrapper adding another unknown write; it still trips the write-failure gate. A required terminal rollback cannot drain.

An error-only insert adapter cannot distinguish rollback from commit then error; on admitted work the legacy ticket remains busy. An outcome-only executor finish requires exactly one terminal bit and no error. Legacy inactive Stop still uses its bool/error contract. Unowned managers have no admission ticket. There is no new release, recovery or reconciliation mechanism for retained obligations.

## Verification

Base `1545cbf0dc03895773f1efc53688dba1293bc70c`, with existing in-progress task storage changes. All fixtures used test-owned memory or disposable SQLite, including ownership capabilities; no deployment or live state. From `source/server`, run each command both normally and with `-race`:

- Red, before changing production code: `go test ./internal/{taskrun,server} -run '^(TestContradictoryTaskStorageRetainsObligation|TestPhase4TaskStorageSQLite)$' -count=1 -timeout=90s` (exit 1 both ways). Lost tickets on affirmative replies plus error and legacy insert after commit; both legacy finish bits triggered a callback and sibling wake; a proven rollback registered a second foreground write.
- Green: `go test ./internal/taskrun -count=1 -timeout=120s` and `go test ./internal/server -run '^(TestPhase4TaskStorageSQLite|TestWorkerPersistenceTerminalDrain)$' -count=1 -timeout=90s` (exit 0 each, normal and race). Includes changing the disposable durable epoch between an inactive Stop's read and update: the task stayed accepted, the original ticket retained its required write, and no callback fired. The duplicate-terminal inactive Stop case separately checks the callback lifetime.

Focused package and adapter verification only, not the full server or repository suite. Failure injection at adapter boundaries models atypical affirmative/error replies; it does not establish the frequency of such replies in production.
