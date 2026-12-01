# Phase 4: losing the foreground response after assistant append

`TestForegroundDeliveryLossSQLite` sends one `StreamProcessRequest` over loopback TCP. A synthetic runner calls the real assistant persistence callback, then waits before returning the final text. A second SQLite connection must see the committed assistant row before the test closes the foreground client connection. The runner must observe cancellation, and the client must receive a canceled stream without a final response. A separate connection requests terminal close while the runner is still held; neither case may release the original epoch yet.

| Storage result before disconnect | After the runner and handler join | Ordinary destination resume |
| --- | --- | --- |
| SQLite acknowledged the append | No unknown write; source teardown completes and the exact original epoch is released | Ready under a different epoch; stale append refused, fresh append succeeds |
| Legacy adapter committed the same append but returned an error | One unknown write already present before disconnect remains on the sealed original ticket | Refused; original host and epoch remain owned |

The independent read is a test assertion, not reconciliation. Both cases check one runner invocation and one assistant row after resume/refusal; the only additional row in the clean case is the deliberate fresh-owner write. The runner gate is released on failure as well as success. The dedicated foreground server waits for handlers and its serve goroutine is joined before fixture teardown.

Scope: temporary database, diagnostics and loopback listeners only. This covers loss before the **final** response, not loss of every progress frame, a torn SQLite commit, a process crash, authenticated installed terminals, real inference, or client retry policy. The lost storage acknowledgement is injected at the adapter return, not by faulting the SQLite driver. The legacy adapter records generic uncertainty, not necessarily a turn-specific first-failure category. No production change or full-phase qualification.

Focused verification (both exited 0 from the worktree root):

```sh
go -C source/server test ./internal/server -run '^TestForegroundDeliveryLossSQLite$' -count=3 -timeout=45s
go -C source/server test -race ./internal/server -run '^TestForegroundDeliveryLossSQLite$' -count=10 -timeout=120s
```
