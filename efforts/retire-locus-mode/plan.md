# Retire locus_mode

Remove the four-value `locus_mode` governor end to end. Primary placement is
decided by the configured provider set (cloud, local, or mixed, in order) plus
task assignments; no replacement knob. See `spec.md` for the decision record.

## Phase 1 — Core removal in the routing engine

Objective: delete the locus package and every read in the dispatch engine,
inference router, and startup fallback, so that routing resolves purely by
task assignment and provider set. The local-startup-failure fallback is kept
as the provider-set failover; only its locus gating is removed.
Files: internal/locus/, internal/dispatch/engine.go,
internal/dispatch/startup_fallback.go, internal/inference/router.go,
internal/inference/task_assignment.go (comment fix only),
internal/dispatch/*_test.go, internal/inference/*_test.go.
Tests: rewrite locus-pinning tests to pin post-removal behavior — local
placement via task assignment, primary-chain failover, `SelectDestination`
without mode override.

- [~] Delete `internal/locus` package and its tests
- [ ] Remove `Engine.modeFn` / `NewEngine` mode parameter and `routingSnapshot()` mode override (engine.go); update `toolstack.EngineDeps.LocusMode` wiring
- [ ] Remove the locus gating from `startupFallback` (startup_fallback.go); keep local-startup-failure → next-provider behavior
- [ ] Remove `Tiers.Mode` and `Select(mode, role)` mode parameter; remove `SelectDestination`'s `*_only` cross-tier vetoes (router.go)
- [ ] Remove the stale `qwen3next`-era comment in task_assignment.go if it references locus tiers
- [ ] Rewrite engine/router tests: pin task-assignment routing and primary-chain failover without locus

## Phase 2 — Server-side consumers

Objective: remove the remaining server-side locality gates, validation, and
telemetry so no code reads a locus mode.
Files: internal/managedrouting/selection.go, internal/modelwindow/modelwindow.go,
internal/visioninspect/locus.go, internal/agent/agent.go, internal/runner/core.go,
internal/dispatch/startup_fallback.go (CurrentRoute notice), plus tests.
Tests: rewritten gating tests — modelwindow meters by local runtime presence,
vision failover works in both directions, runner fallback targets the primary
chain.

- [~] `managedrouting`: remove the `LocusMode` tier preference in `developerPreference` (selection.go); developer preference resolves from the provider set alone
- [ ] `modelwindow`: replace `LocusMode` switch with runtime-window selection based on the actual provider/locus of the selection (modelwindow.go)
- [ ] `visioninspect`: remove `cloudAllowed`/`localAllowed` mode gates; vision failover tries the configured providers in order (locus.go)
- [ ] `agent.go`: delete dead `currentLocusMode()` and `SetLocusModeGetter`
- [ ] `runner/core.go`: remove `startFields["locus_mode"]`, the `mode.Main()` fallback-target read, and the `"Locus: "` error path; fallback target is the primary chain
- [ ] Remove `FellBack`/`Notice` locus wording from `startupFallback.CurrentRoute` if it reports mode names
- [ ] Rewrite affected tests (managedrouting, modelwindow, visioninspect, runner)

## Phase 3 — Config, persistence, and cmd/cercano

Objective: remove the config key and every cmd/cercano seam, while old config
files with `locus_mode` still load (tolerated, ignored, warned, never persisted
back).
Files: pkg/config/config.go, pkg/config/setup_reset.go, pkg/setupstate/state.go,
cmd/cercano/main.go, cmd/cercano/development_host_production.go,
cmd/cercano/production_composition.go, cmd/cercano/production_recap_route.go,
pkg/config/*_test.go, setupstate tests, cmd/cercano/*_test.go.
Tests: legacy `locus_mode`/`local_*` keys load with warning and are not
persisted; `--setup` reset no longer lists the key; dev-host validation works
without the mode.

- [~] Remove `LocusMode` field, default, and validation from `pkg/config`
- [ ] Add tolerated-and-ignored legacy key path: `locus_mode` (and `local_*` spellings) dropped with a one-line deprecation warning, never persisted (extend `applyLegacyLocalKeys`)
- [ ] Remove `locus_mode` from `setupResetRoots` (setup_reset.go)
- [ ] Remove `LocusMode` from setupstate (state.go); handle old persisted values on read (ignore)
- [ ] Remove `shouldWarnCloudRebuildFailure` mode read (main.go): warn on cloud-profile rebuild failure unconditionally when a cloud profile is active
- [ ] Remove dev-host `ParseMode` check, `open_only`/`cloud_only` branches, `local :=` gate (development_host_production.go)
- [ ] Remove `SetLocusModeGetter` wiring and the `LocusMode` closure (production_composition.go)
- [ ] Remove the recap-route mode override and pass assignment destination directly (production_recap_route.go)
- [ ] Rewrite config/setupstate/cercano tests; add legacy-key load test

## Phase 4 — Transport (proto, agentclient)

Objective: remove `locus_mode` from the wire with reserved field numbers, and
drop the client-side field surface.
Files: source/proto/agent.proto, source/server/pkg/proto/agent.pb.go,
source/server/pkg/proto/agent_grpc.pb.go, source/server/pkg/agentclient/client.go,
internal/server/server.go (config get/update/broadcast/watcher),
internal/server/*_test.go.
Tests: config get/update round-trips without the field; watcher no longer
reports locus changes; cfg_race and locus_resolve tests removed or rewritten.

- [~] Remove `locus_mode` fields from `UpdateConfigRequest` (field 8), `GetConfigResponse` (field 11), `ConfigSnapshot` (field 1); reserve numbers 8/11/1 respectively
- [ ] Regenerate proto with pinned toolchain (`--proto_path=proto`); verify generated diff is minimal
- [ ] Remove `LocusMode` from agentclient `Config`/`ConfigUpdate` and its proto mapping (client.go)
- [ ] Remove server-side config handling: validation, mutation, `locus_mode` change reporting, `LocusMode()` accessor, watcher locus delivery (server.go, config_watcher.go)
- [ ] Remove/rewrite locus transport tests (locus_resolve_test.go, config_watcher locus cases, cfg_race_test.go locus race)

## Phase 5 — CLI surface

Objective: remove the user-facing locus surface — slash command, wizard gating,
tier-picker consumers — without changing wizard flow for cloud or open users.
Files: clients/cli/internal/slash/locus.go, clients/cli/internal/wizard/wizard.go
and wizard_*.go, clients/cli/internal/ui/* (LocusMode reads if any remain),
slash/wizard/ui tests.
Tests: wizard runs cloud and open steps unconditionally per configured
profiles/runtime; `/locus` no longer exists; no CLI compile references remain.

- [ ] Delete the `/locus` slash command and its tests (slash/locus.go)
- [ ] Remove `ModeUsesCloud`/`ModeUsesOpen` gating; cloud steps run when a cloud profile is configured, open steps when an open runtime is configured (wizard.go, wizard_*.go)
- [ ] Remove `StepLocus`/locus state from wizard state and setupstate flow constants
- [ ] Remove any remaining CLI reads of `LocusMode` (config snapshot consumers)
- [ ] Rewrite wizard/slash/UI tests

## Phase 6 — Docs

Objective: maintained docs describe routing without locus; historical
locus-only docs are deleted.
Files: docs/features/cloud-routing.md, docs/agent/dispatch-engine/design.md,
docs/agent/self-dev.md, docs/agent/session-model.md,
docs/features/setup-wizard/README.md, plus locus-only docs (e.g.
docs/features/locus-mode.md if present).
Tests: docs-only; verify no `locus_mode` references remain in maintained docs
(grep).

- [ ] Rewrite maintained docs to describe primary-set + task-assignment routing
- [ ] Delete locus-only historical docs and their links
- [ ] Grep docs for remaining `locus` references; clean up

## Phase 7 — Verification and landing

Objective: full build, vet, and focused test suites green; no locus references
remain anywhere; commit.
Files: whole repo.
Tests: `go build ./...` and `go vet ./...` in source/server and
source/clients/cli; focused suites for touched packages (dispatch, inference,
runner, managedrouting, modelwindow, visioninspect, agent, config, server,
cmd/cercano, slash, wizard, ui).

- [ ] Grep repo for `locus` — remaining references must be intentional (legacy-key tolerance, git history) or removed
- [ ] `go build ./...` + `go vet ./...` for both modules
- [ ] Run focused test suites for all touched packages
- [ ] Full `internal/server` suite
- [ ] Commit with conventional message
