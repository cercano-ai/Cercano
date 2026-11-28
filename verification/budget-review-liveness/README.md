# Scoped budget-review liveness verification

Base: `465ddd9a3172ef26adeac0fed9272fe4b0c32243` (`feat/budget-extensions`).

## Red, before implementation

`red.log`: `go test ./internal/server -run '^TestBudgetReviewUnsupportedLaunchExhausts$' -count=1 -v` from `source/server`, exit 1 against the base implementation with the initial regression fixture.

The nested, missing-parent, worker-after-enable, and default-worker-after-enable cases each timed out after two seconds with `pending=true`. Worker-before-enable passed. These failures reached the actual manager, dispatch engine, and tool loop, rather than failing routing setup. The final test additionally covers nil capability and native idle/busy cases; its host-configuration calls use the new eligibility API.

## Green, final implementation

All commands below run from `source/server`:

- `green-focused.log`: `go test ./internal/server ./internal/taskrun ./internal/hostsvc/tools -run Budget -count=1 -v` (pass).
- `green-packages.log`: `go test ./internal/server ./internal/taskrun ./internal/hostsvc/tools ./internal/dispatch ./internal/agent -count=1` (all five packages pass).
- `green-race.log`: `go test -race ./internal/server ./internal/taskrun ./internal/hostsvc/tools ./internal/dispatch ./internal/agent -count=1` (all five packages pass).
- `build.log`: `go build -o bin/cercano ./cmd/cercano/` (exit 0).

The regression fixture uses a deterministic scripted provider, temporary stores, and the real host manager/dispatch/tool loop. It does not spawn a worker process or call a live provider. Unsupported launches remain valid, retain immediate-parent identity and partial text/tool evidence, terminate with iteration exhaustion, and create neither a durable pause nor a pending parent/root review. Native idle and busy launches retain durable pauses. Existing budget lifecycle tests also exercise scheduler deferral, authorization, approval/decline/stop, and launching-turn cancellation independence.

## Scope and remaining gaps

This is launch-time eligibility, not nested extension support. The host checks persisted native immediate-parent identity and selected execution mode; no dispatch/model field can provide capability. Startup execution-mode selection is tested in both enable/switch orders (including the default worker selection). Live worker-process end-to-end behavior is not exercised; the guard prevents such launches acquiring extension pauses in the real manager.

The full repository test suite and live-provider tests were not run. Failed/undecided review reoffering, nested extension support, restart resume, and saved configuration remain separate unfinished work. No personal configuration/database, restart, push, landing, or client-workspace-execution changes are part of this fix.
