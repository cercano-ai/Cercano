# Source terminal-close observation

The approved additive amendment covers only an intentional terminal release on the selected source. `ObserveTerminalClose` requires the same loopback authorization and exact target identity as lifecycle controls, plus the source host, conversation and opaque ownership epoch. The request has only `LifecycleIdentity target = 1` and `LifecycleOwner owner = 2`; the response has only `TerminalCloseState state = 1`.

| `TERMINAL_CLOSE_STATE_` value | Evidence on this source |
| --- | --- |
| `NO_EVIDENCE` (0) | No matching local record. This includes eviction or process restart; it does not prove release. An old peer without the RPC returns `Unimplemented`, not this state. |
| `PENDING` (1) | Accepted drain with no known blocker, or release/unlock/cleanup still running. |
| `BLOCKED` (2) | Broker reports uncertainty, failed joins or fenced required writes, or terminal release/finalization returned an error. Cleanup failure remains blocked even after SQLite shows `released`. |
| `COMPLETE` (3) | The exact terminal release returned successfully, including unlock, required cleanup and host-ticket completion. |

The source remembers the last 64 accepted terminal closes in acceptance order. Independently, each in-flight close remains observable until its callback settles, including while cleanup is running. Active bookkeeping scales with concurrent closes, not historical closes. Reads do not extend retention. A late result does not reinsert an evicted close. Reads need neither the lifecycle mutex nor a journal/store access. No state grants acquisition, retirement, stop or recovery authority. Destination waits, old-peer handling and end-to-end resume remain outside this slice.

## Verification

Starting revision `5aa9f817c118a596675fd2dd0a94b3f1ae9d8caf`; Go 1.26.3 darwin/arm64. Commands from the repository root (exit 0):

```sh
source/proto/generate.sh
export CERCANO_DISABLE_CREDENTIALS=1
go -C source/server test ./internal/server -run '^TestObserveTerminalClose' -count=1 -timeout=90s
go -C source/server test -race ./internal/server -run '^TestObserveTerminalClose' -count=5 -timeout=120s
```

Disposable SQLite, loopback gRPC and fixture authorization only. Tests cover synchronous and asynchronous release, observation during a held cleanup callback, cleanup error after durable release, unresolved persistence, exact selection, missing authorization, FIFO eviction, unchanged pending admission and continued usability of a pending launch receipt. No full suite, installed host, injected OS unlock error or destination integration claimed.
