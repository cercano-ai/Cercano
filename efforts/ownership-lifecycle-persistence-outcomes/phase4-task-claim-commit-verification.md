# Task terminal and initial wake claim: lost SQLite replies

`TestPhase4TaskStorageSQLite` already loses an insert reply and tests terminal rollback. `TestPhase4CompletionWakeSQLite` already loses a notification acknowledgement. Neither loses the first successful terminal or claim reply. `TestPhase4TaskAndClaimCommitReplies` holds each missing reply after the typed SQLite method returns, reads the committed row from a second connection, invokes ordinary terminal close, then substitutes unknown evidence with an error. The executor is counted; the owned callback delegates to the server scheduler.

| Reply | Durable task after close/resume | Owned callbacks / inference turns | Destination resume |
|---|---|---|---|
| Terminal lost | First completed result, pending, unclaimed | 0 / 0 | Refused; original host and epoch retained |
| Initial claim lost | First completed result, pending, claimed | 1 / 0 | Refused; original host and epoch retained |
| Both delivered | Same first result, handled, claimed | 1 / 1 | Ready under a fresh epoch; old capability cannot append |

All three execute the task once and produce zero destination inference turns. In the delivered control, close follows successful handling so cancellation does not mask the positive result. Both loss cases retain a sealed ticket for the exact original owner with one unknown write and no outstanding joins.

Focused gates passed in the execution worktree, from `source/server`:

```sh
re='^TestPhase4(TaskAndClaimCommitReplies|TaskStorageSQLite|CompletionWakeSQLite)$'
go test ./internal/server -run "$re" -count=1 -timeout=60s
go test -race ./internal/server -run "$re" -count=5 -timeout=120s
```

Limits: disposable local SQLite, loopback lifecycle RPC, in-process executor/provider. The fault is a discarded application-level storage reply, not OS process death or SQLite commit failure. No-replay assertions cover the exercised completion and ordinary close/resume boundaries, not arbitrary later recovery or human action. No live host, whole-phase gate, or installed ledger callback claim.
