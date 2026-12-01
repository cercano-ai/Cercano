# Phase 4 verification: foreground user input at the SQLite acknowledgement boundary

`TestPhase4ForegroundInputAppendAcknowledgement` fills the input-side gap. `TestForegroundCallbackCloseResume`, `TestForegroundTerminalDrain`, and `TestForegroundDeliveryLossSQLite` cover assistant output; `TestForegroundContextUsageTerminalDrain` covers usage-cache writes. The persistence-service refusal tests cover classification without a terminal release and successor resume.

The probe submits one input per case through the production `StreamProcessRequest` RPC, using the host's real persistence callback and scoped accounting. A minimal runner invokes that callback with the request input and emits no assistant writes. The storage seam wraps `AppendResult` on disposable SQLite; separate connections inspect turns and ownership, never supplying reconciliation evidence. Both cases stop the callback at the write boundary, prove a registered but unreported write and joined callback on the exact original owner, and issue intentional terminal release while the write is held.

- **Canceled before SQLite write:** the RPC is canceled and the test waits for the server's append context to observe cancellation before calling real SQLite. SQLite returns `OutcomeNotEntered` with a direct `*TurnWriteRefused`. No turn is written and the sealed scope has no unresolved write. After actual source teardown, ordinary resume acquires on B with a fresh epoch. The old capability is refused; the fresh capability writes a distinct sentinel.
- **Committed, storage acknowledgement lost:** SQLite returns `OutcomeCommitted` before the barrier; a separate connection sees the exact input row while release is pending. Only the returned acknowledgement is replaced with `OutcomeUnknown`. The foreground stream fails without a final response. One unknown write remains on the sealed ticket for the exact original epoch, terminal close is blocked, and ordinary resume refuses ownership. The same single input remains durable. Neither case resubmits input or uses recovery.

## Red result (2026-12-01)

The pre-write case passed. The lost-ack case passed the durability, foreground failure, drain, and resume assertions, but failed the diagnostic assertion: the ticket records `FirstFailure.Category` and `FirstUnresolvedReason` as `unknown` rather than `turn_write_failed`. `foregroundWrite` records the result first; `WriteAttempt.Record` then installs generic first-failure diagnostics before `PersistTurn` can report `CauseTurnWrite`. The test retains this failing assertion; no production fix is in this checkpoint.

From `source/server`, focused verification (both runs reproduced the same diagnostic failure; the race run reported no data races):

```sh
GOPROXY=off GOSUMDB=off go test ./internal/server -run '^TestPhase4ForegroundInputAppendAcknowledgement$' -count=1 -timeout=45s
GOPROXY=off GOSUMDB=off go test -race ./internal/server -run '^TestPhase4ForegroundInputAppendAcknowledgement$' -count=1 -timeout=45s
```

This is a user-append probe, not coverage of encoding failures, cancellation inside a SQLite transaction, inference behavior, or the whole phase.
