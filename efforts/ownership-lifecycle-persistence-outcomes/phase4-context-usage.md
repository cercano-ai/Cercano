# Phase 4 — foreground request context-usage cache

## Production path and lifetime

`Server.persistTurnContextUsage` is the only production caller of `RecordTurnContextUsage`; it is called by `brokerSink.RecordRequestAccounting`, which updates the live meter first. The foreground caller is the tool-loop branch of `StreamProcessRequest`. `beginForegroundTurn` installs the ownership capability, `OperationScope`, failure recorder and `ForegroundAccounting`; `foregroundStream.Context` exposes that context to `streamConversationTurn`. Its ordinary `beginTurn` derives usage attribution and then uses `context.WithCancel(parent)` in the turn broker, both preserving parent values. The host sink captures this derived context when it is constructed and passes it back to persistence, rather than using a provider or worker context. Unary `ProcessRequest` and the streaming agent fallback do not use this sink.

In-process `runner.Core` calls the sink from its `agent.LoopRequestAccounting` callback. For worker turns, the same runner callback writes a `WorkerToHost_RequestAccounting` message via `streamEventSink`; `workerRunner.RunTurn` dispatches it synchronously to the host sink, which still has the original host turn context. The values need not cross the worker transport. `streamConversationTurn` joins its runner before foreground finalization. The reserved completion path supplies its own lease context and does not acquire foreground accounting through this change. The test exercises the production streaming and in-process runner path, not the worker transport.

## Storage evidence and policy

The concrete SQLite store exposes `SaveContextUsageResult`; the legacy `SaveContextUsage` returns only its error. For `Source == "turn"` the result is from an upsert on `conversation_request_usage`. In coexistence, `execTargetResult` uses the owner-fenced transaction: refusal before DML is non-entry, successful rollback of execution failure is rollback, ambiguous commit or rollback acknowledgement is unknown, and successful commit with positive affected-row evidence is committed. An error-only or nil legacy result is not proof of any of those outcomes. Neither the previous cache row, a subsequent read, nor a successful turn append proves this attempt's outcome.

`RecordTurnContextUsage` already documents the snapshot as explicitly best effort and historically logs and drops failed writes without requiring retry or failing the response. For this cache only, register `AbandonIfNotApplied` before storage: confirmed commit or authoritative no-op fulfills; proven non-entry or rollback can be dropped; missing or unknown evidence stays unresolved. Unscoped callers still use the legacy method directly. Scoped legacy stores also use that method, but record unknown for either return value. Unknown records `usage_write_failed` as first-cause provenance if none is present; it does not invoke the turn-response failure gate or add a second obligation. `foregroundWork.finishResult` seals through `OperationScope.Finalize`; it does not supply missing evidence or clear a different unresolved write.

No automatic retry, cache readback, or release policy for an ambiguous commit is defined here. If unknown usage writes are ever to permit ordinary resume, that needs a separately approved settlement mechanism, not a stronger interpretation of this cache's best-effort contract. Whether assistant-output encoding failure or refused recap scheduling must retain their handoff obligations is separate and not decided here.

## Disposable SQLite probe and checks

The pre-conversion lost-ack probe delegates to the real SQLite `SaveContextUsageResult`, injects an error only after `OutcomeCommitted`, and checks the committed turn-usage row through a separate connection. On the pre-conversion persistence code (`27c9ed94b`, also rechecked via a temporary Go overlay), the streaming turn succeeded, terminal close released the source, and loopback resume admitted a fresh owner even though the acknowledgement was lost. The sealed scope had `UnknownWrites:0`; the baseline probe intentionally failed on that result.

`TestForegroundContextUsageTerminalDrain` now checks one independently registered write while acknowledgement is held across terminal close. On confirmed commit it waits for source teardown before resume, verifies a fresh epoch and a usable fresh capability, and rejects the stale capability. On lost acknowledgement it verifies a successful response and independent assistant append, one unknown usage write with usage provenance, and refusal to resume while the exact source epoch remains owned. The earlier-uncertainty control confirms that a successful usage write cannot erase a separate unknown write. `TestSaveTurnContextUsageEvidence` covers legacy entry points and proven non-application.

Focused normal and race checks (both passed three repetitions; offline dependency resolution):

```sh
cd source/server
export GOPROXY=off GOSUMDB=off
pattern='^(TestForegroundContextUsageTerminalDrain|TestSaveTurnContextUsageEvidence|TestRecordRequestAccounting_.*|TestMeterUsesServingModelAndRejectsStaleGeneration|TestOperationScope.*|TestContextUsage_.*|TestPhase1TerminalCloseResume)$'
go test ./internal/{server,hostsvc/persistence,broker,conversation} -run "$pattern" -count=3 -timeout=90s
go test -race ./internal/{server,hostsvc/persistence,broker,conversation} -run "$pattern" -count=3 -timeout=90s
```

Only disposable fixtures and loopback servers were used. No full-suite, worker-process, real-provider or installed-terminal qualification is implied.
