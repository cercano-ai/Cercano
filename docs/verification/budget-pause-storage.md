# Budget pause and reviewer claim: SQLite acknowledgement boundary

**Red (committed-with-error, before the fix).** On `8d4957419` plus the inherited budget-pause work, the test-only adapter let the real SQLite claim complete, then returned `applied=true`, `OutcomeCommitted` (evidence `2`), and the ordinary `probe ordinary reply error`. The command below exited 1 for both approve and decline. An independent SQLite read before releasing the reply gate observed `running` with no pending request (approval nonce or declined receipt). Both reviews returned the original error and neither signaled the executor. The reviewer ticket disappeared; after manager close there were zero tickets, no resumes or callbacks, and ordinary owner close incorrectly returned `nil`.

```
GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local go test ./internal/taskrun -run '^TestScopedBudgetStorage$/(approve|decline)/^committed-error$' -count=1 -v
```

**Earlier red (inherited lost-ack characterization).** On feature commit `70fcc0f1c`, the `source` archive plus the two instrumentation/test files from `/tmp/pause-probe.174mXk` reproduced all nine `TestArchivePauseProbe` cases (`/tmp/current-pause.MyUcaT/repro.log`). That probe passes when it reproduces the defect. Lost pause acknowledgement left a durable pending `safe_paused` row, but accounting came from a later attempted terminal update. Lost approve and decline acknowledgements left `running` with the decision already stored: no resume or callback, yet no reviewer ticket after return, zero tickets after manager close and an ordinary successor could acquire. A durable row is not proof returned to the caller.

**Green.** `TestScopedBudgetStorage` uses a fresh coexistence database for each case. A trigger forces real statement failure/rollback; for lost ack the test substitutes unknown after the real conditional update commits. A barrier holds the result in flight for an independent SQLite read, ticket snapshot and, in three additional cases, an owner fence. No production storage hooks.

| Result | Budget pause | Approve / decline claim |
|---|---|---|
| Acknowledged | Park; manager close preserves pending row. | Signal once; approve continues once, decline fails with partial work. |
| Verified rollback | Ordinary failed execution and completion callback. | Reviewer ticket drains; no signal. A new explicit decision on the still-pending request can succeed. |
| Lost acknowledgement | No scheduling hint or terminal update. The original execution ticket retains one unknown. | No signal, second decision, or terminal update. The exact reviewer persistence ticket retains one unknown after return; the execution ticket drains on manager close. |

| Committed with ordinary error | Original error; no waiter or scheduling hint. The original execution scope retains one failed handoff. | Original error; no signal or second decision. The original reviewer scope retains one failed handoff. |
| Panic after SQLite commit, before reply | Unwinds; no terminal attempt. Original execution scope retains one unknown write. | Original panic propagates; no signal or second decision. Original reviewer scope retains one unknown write. |

Clean commits and verified rollbacks release and a different epoch reads the expected row. A committed-with-error write is settled, not unknown: the matrix asserts one failed required handoff, zero unknown writes, and ordinary close busy after manager close. The unknown controls retain one unknown write and no failed handoff. Partial output and the durable row remain intact, with no terminal write attempt in either blocked case. For both lost acknowledgement and committed-with-error, force fencing while the reply is gated preserves the exact original ticket; the handoff is reserved before storage, not registered after the fence.

Offline verification from `source/server`:

```
export GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local
go test -race ./internal/taskrun ./internal/broker ./internal/conversation -count=1
go test -race ./internal/taskrun -run '^TestScopedBudgetStorage$' -count=5
```

**Limits.** These are local SQLite/reply and admission interleavings, not process-death or multi-host fault tests. The manager keeps the uncertain execution entry to exclude in-process stop, review and recovery; it is not a durable reconciliation record. Close is not permission to release: inspect broker obligations, not only terminal-write errors. This intentionally sacrifices availability for that owner. Clearing an unknown or recovering authority would require separate policy; reading the row, retrying the write, or treating cancellation as a decision is not such a policy. Error-only adapters retain their old behavior and do not manufacture storage evidence. No schema, takeover, or budget policy change.
