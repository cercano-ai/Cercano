# Budget-extension final regression gate

Date: 2026-11-28. Base: `11aa756c9ad085404ca78a0992163173bd23f67d`.
Only test/documentation changes; no production behavior change.

## Regression and integration review

`TestBudgetReviewRecoveryPreservesFrozenPolicy` uses a temporary SQLite store
and scripted provider. It pauses at original allowance `(1 iteration, 1000
tokens)` with multiplier 3, closes/reopens the store, and configures multiplier
5 through `ConfigureBudgetReviews`. It checks unchanged original allowance,
usage, grants/execution descriptor, and ceiling `(3, 3000)` before recovery,
after recovery, and after an approved continuation reaches its next pause.
Iteration allowance becomes 2, not a fresh budget; cumulative usage becomes
`(2, 60)` from `(1, 30)`. Final approval completes without replaying either read.
This is deterministic store-reopen/startup recovery, not a live-process restart.

Independent source inspection found no integration mismatch in the latest
startup hooks: `cmd/cercano/main.go` configures reviews after services and runner
installation; `cmd/agent/main.go` configures after saved config installation,
but has no dispatch manager, so explicit enablement fails. The latter limitation
is now documented in `budget-extensions.md`.

CLI inspection confirms `safe_paused` remains live/nonterminal but non-streaming,
clears stale tool activity, is excluded from working-agent animation, and is
labelled “awaiting budget review” (`chat_tabs.go`, `task_subscription.go`,
`working_agent_tabs.go`). No wiring defect confirmed.

## Exact verification commands and outcomes

Working directory `source/server`:

```sh
go test ./internal/server -run TestBudgetReviewRecoveryPreservesFrozenPolicy -count=1
# PASS, exit 0 (4.202s)

go test ./internal/agent ./internal/conversation ./internal/dispatch ./internal/taskrun ./internal/hostsvc/tools ./internal/server ./internal/runner ./pkg/config ./cmd/cercano ./cmd/agent -count=1
# PASS all 10 packages, exit 0 (125.372s)

go test -race ./internal/agent ./internal/conversation ./internal/dispatch ./internal/taskrun ./internal/hostsvc/tools ./internal/server ./internal/runner ./pkg/config ./cmd/cercano ./cmd/agent -run 'Budget|SafePause|Checkpoint|Continuation' -count=1
# PASS, exit 0 (12.767s); pkg/config and cmd/agent had no matching tests

go build ./cmd/cercano ./cmd/agent
# PASS, exit 0 (4.332s)
```

Working directory `source/clients/cli`:

```sh
go test ./... -count=1 && go build ./...
# Initial concurrent gate: test exit 1; build skipped.
# TestInstalledSessionSelection and TestInstalledSessionDefaultDiscovery hit
# their 3-second fixture deadlines (signal: killed); all other packages passed.

go test ./... -count=1; tests=$?; go build ./...; build=$?; printf '\nCLI_TEST_EXIT=%s CLI_BUILD_EXIT=%s\n' "$tests" "$build"; test "$tests" = 0 && test "$build" = 0
# Serial retry after concurrent server gates completed: all tests PASS,
# CLI_TEST_EXIT=0 CLI_BUILD_EXIT=0, overall exit 0 (10.871s).
```

The initial CLI timeout is recorded rather than hidden; its cause was not proven.
No unrelated timeout/test behavior was changed and successful suites were not
repeated. No push, landing, deployment, or live restart was performed.
