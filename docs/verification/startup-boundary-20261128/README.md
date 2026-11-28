# Startup-boundary investigation resumed, 2026-11-28

Baseline: `a4be4264c8c8e81c05e00d81b20b03d766b9b143`; Go 1.26.3 darwin/arm64.

## Preserved evidence / limits

Initial tracked worktree was clean. Existing untracked `.cancellation-land-20261128/worker-{red,green,race,regression}.log` files were inspected and left unchanged. Those logs concern history/skills fixture work, not the three startup failures. A worktree-local filename search found no prior startup investigation logs. `task_inspect(task_4886180f54e543e73d9da3981899bbf0)` returned `task not found in this conversation`; the interrupted child's race outcomes therefore cannot be certified here. Original gate failure stack traces/error text were not available in this run. Reported previous passes are not counted as new verification.

## Sequential reduced probes

Commands below ran from `source/server`, one command at a time, with complete stdout/stderr captured in the adjacent named logs. Every command exited 0. No timeout values in tests were changed, and no tests were skipped to obtain these results.

| Package / exact test (`-run '^NAME$'`) | Normal log / result | Race log / result |
| --- | --- | --- |
| `./internal/brewrestart` / `TestNativeCoordinatorRestartsWithoutClients` | `brewrestart-normal.log`: 5/5 | `brewrestart-race.log`: 5/5 |
| `./internal/server` / `TestInstalledWorkerSuccessfulTurnAfterAliasSwitch` | `server-normal.log`: 5/5 | `server-race.log`: 5/5 |
| `./internal/worker` / `TestSpawnWorkerStartupFailureReapsExactChild` | `worker-normal.log`: both cancel and exit 5/5 | `worker-race.log`: both cancel and exit 5/5 |

Normal flags: `go test PACKAGE -run '^NAME$' -count=5 -timeout=120s -v`.
Race flags: `go test -race PACKAGE -run '^NAME$' -count=5 -timeout=120s -v`.

Then expanded to package-order/resource interaction via the unmodified full server suite:

```
go test ./... -count=1 -timeout=180s
```

Result: exit 0, 105.716 seconds wall time; complete output in `full-server.log`. Target packages passed in 72.131s (brewrestart), 44.924s (server), and 58.642s (worker). The expanded suite did not reproduce the startup failures either. Full-suite race testing was not run.

## Boundary observations, not a root-cause claim

- Coordinator fixture crosses executable copy/start, fixture TCP listen, and `1-ready` file before restart coordination (`coordinator_darwin_test.go:152-203`). Its readiness helper reports only `fixture did not become ready` after ten seconds (`:139-149`); without the original failure text it is not possible to identify which readiness boundary failed in the gate.
- Installed worker writes its identity marker before binding its Unix socket (`installed_worker_turn_test.go:29-54`). Current successful runs additionally prove pinned executable identity, a provider call, final response and persisted turns, not merely child launch. Adjacent logs retain actual per-run child identities and provider counts.
- Early-exit worker fixture writes its PID then exits 7; parent independently waits for socket readiness and kills/reaps on readiness failure (`spawn_unix_internal_test.go:76-130`, `spawn.go:214-217`). Prediction from that control flow: even an immediate shell exit will take approximately the fixture's two-second context deadline, since readiness does not observe child exit. All ten new exit-mode probes took 2.01 seconds. This explains the measured successful early-exit-test duration, **not** the reported intermittent gate failure. Each passing probe also asserted the exact child disappeared via ESRCH.

No failing minimal case or divergent signal was obtained, so no production/test behavioral fix is justified. No timeout increase, skip, host restart, push, or live-state adjustment was made. Remaining limitation: these repetitions and one broader suite pass do not identify or exclude intermittent launch/resource/environment failures; original failure diagnostics or a failing reproduction are still needed to attribute a mechanism. This checkpoint records evidence only, not a claim that the three historical failures are fixed.
