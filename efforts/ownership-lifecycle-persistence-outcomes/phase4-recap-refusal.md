# Phase 4: post-append recap refusal

## Reproduction

`TestPhase4PostAppendRecapRefusal/refused` uses the production persistence callback and prepared scheduler on disposable SQLite. It closes a terminal over loopback while the foreground operation still holds its ticket, persists the assistant reply, then hits a fenced recap generator. Before the fix, the saved reply was present but terminal release did not relinquish ownership and the destination could not resume. The response gate reported `foreground operation failed`; the sealed scope had `PendingHandoffs:1`, `OutstandingJoins:1`, and `UnknownWrites:0`.

Reconfirmed without resetting the working tree: populate a temporary Go overlay (`{"Replace": {"<absolute original path>": "<temporary copy>"}}`) with `git show 523dd8b9c:source/server/internal/<file>` for `agent/owned_scheduling.go`, `agent/owned_scheduling_test.go`, `conversation/foreground.go`, `hostsvc/persistence/persistence.go`, and `recap/owned_schedule.go`. Leave the lifecycle test in the working tree. `go -C source/server test -overlay="$overlay" ./internal/server -run '^TestPhase4PostAppendRecapRefusal$/^refused$' -count=1 -timeout=30s` failed as expected, after asserting that resume stayed blocked and the original epoch remained owned.

## Policy and limits

- Only the persistence service's post-assistant-append path can settle this recap handoff by skipping it. It requires positive commit evidence from the accounted append and a direct refusal emitted by the recap generator when fenced or closed before registration (no ticket, timer, or callback). A successful legacy append alone is not commit evidence. The skip creates no retry obligation.
- Generic cancellation, wrapped errors, other admission errors, and accepted job outcomes do not qualify. The ordinary recap scheduling entry point still propagates the refusal. Compaction is still a separate required handoff and its refusal remains blocking. Independent persistence uncertainty is unchanged.
- The clean case waits for source cleanup after durable release/unlock and joins the lifecycle critical section before asking the destination to resume. It checks the new epoch, stale-writer refusal, a fresh-owner append, and the saved reply. Controls cover an independent unknown write, a refused compaction handoff, and an accepted recap that blocks release while its write callback is held and still blocks after the SQLite write's acknowledgement is lost.

## Local verification

- `go -C source/server test -race ./internal/{agent,server} -run '^(TestPostAppendRecapRefusalRequiresBothProofs|TestPhase4PostAppendRecapRefusal|TestForegroundCallbackCloseResume)$' -count=10 -timeout=90s` — passed.
- `go -C source/server test ./internal/recap -count=1 -timeout=45s` — passed.
- `go -C source/server test ./internal/{hostsvc/persistence,server} -run '^(TestSaveTurnContextUsageEvidence|TestForegroundContextUsageTerminalDrain|TestPhase4PostAppendRecapRefusal|TestWorkerPostTurn_.*|TestPreparedDispatchChildScheduling|TestPreparedDispatchJoinsChildFinalCallback)$' -count=1 -timeout=45s` — passed, including the neighboring context-usage checks.

Validation used local fixtures and synthetic inference, not live hosts, stores, or providers. No schema or plan status change in this slice.
