# Scoped input append: first-reporter repair

Before changing production, `TestScopedInputAppendFirstReporter` reduced the failure in `95a9d1753fbe` to a broker write attempt: its first observer event already contained `unknown` for both the failure category and unresolved reason. No RPC, SQLite write, or outer callback was needed. The independent-first control passed before the fix.

`foregroundWrite` calls the attempt recorder before its failure callback and before `PersistTurn` receives the error. The repair selects the category inside `WriteAttempt.Record`, under the existing lock, using only the input-specific policy registered before storage entry. The first event and retained ticket now agree on `turn_write_failed` when input is first. Mutation remains unknown; neither the input nor the storage error supplies diagnostic text. The recorder does not issue a write or change disposition, admission, or retry.

With an independent generic unknown first, the reduced test observes one event, two unknown writes on the sealed scope, the original failure and source unchanged, and refusal to relinquish. The unchanged SQLite probe separately verifies exactly one append, blocked terminal release/resume on lost acknowledgment, and ordinary resume after a proven pre-entry refusal.

Verification from `source/server` (all passed, including race runs):

```sh
export GOPROXY=off GOSUMDB=off
go test ./internal/server -run '^TestPhase4ForegroundInputAppendAcknowledgement$' -count=1 -timeout=45s
go test -race ./internal/server -run '^TestPhase4ForegroundInputAppendAcknowledgement$' -count=1 -timeout=45s
R='^Test(ScopedInputAppendFirstReporter|OperationScope.*|TicketDiagnosticAttributionAndFences|FailureDiagnosticSafeAndImmutable|FirstFailureSurvivesDiagnosticLoss|RetainedWriteReporterPreservesSafeCauses|SharedCompletionReporterPreservesSafeCauses|ForegroundCallbackCloseResume|ForegroundTerminalDrain|ForegroundDeliveryLossSQLite|ForegroundContextUsageTerminalDrain)$'
go test ./internal/broker ./internal/server -run "$R" -count=1 -timeout=60s
go test -race ./internal/broker ./internal/server -run "$R" -count=1 -timeout=60s
```
