# Retire locus_mode

## Problem

`locus_mode` (`cloud_only` | `cloud_primary` | `open_primary` | `open_only`) is a
four-value global mode that governs tier preference for Primary-routed dispatches.
Two completed read-only audits (server-side: `internal/`, `pkg/`, `cmd/cercano`;
client-side: CLI TUI, wizard, slash commands, proto, setupstate, docs) established
that the task-routing system already covers every behavior locus governs:

- **Primary** is an ordered provider set that may contain cloud profiles and/or the
  local runtime. The set itself is the fallback chain — a failed provider falls to
  the next entry. Cross-tier preference is a configuration choice (which providers
  you put in the set), not a mode.
- **Explicit local placement** has a first-class `Local` destination in task
  assignments (reconnaissance, mechanical development, git landing, and watchdog
  default there today).
- **Secondary** has its own profile chain, unchanged by this effort.

Locus is therefore a redundant second governor layered on top of routing. Its
costs are real:

- Roughly a dozen consumer sites across the dispatch engine, inference router,
  runner, managedrouting, modelwindow, visioninspect, cmd/cercano, the CLI wizard,
  the `/locus` slash command, config persistence, and docs.
- Two latent bugs: `locus.ParseMode`'s error text lists the retired
  `local_primary|local_only` values, and the `/locus` help text does the same.
- A locus-mode change today does **not** refresh the dispatch graph — it only
  broadcasts an event — so the mode is not even reliably enforced.
- Maintained docs (`cloud-routing.md`, `dispatch-engine/design.md`, `self-dev.md`,
  `session-model.md`, `setup-wizard/README.md`) still describe locus as the
  governor, contradicting the actual routing surface.

## Goals

- Remove `locus_mode` end to end: the config key, the `internal/locus` package,
  every consumer read, the proto transport fields, setupstate persistence and the
  `--setup` reset list, the `/locus` slash command, wizard gating, and the
  routing-engine seams (`routingSnapshot`, `SelectDestination` mode override,
  runner fallback target, `shouldWarnCloudRebuildFailure`, visioninspect gating,
  modelwindow gating, managedrouting developer preference).
- Preserve user-visible behavior: Primary resolves strictly by the configured
  primary provider set — cloud, local, or mixed, in the order configured. The
  set's own chain handles failure.
- Keep the local-startup-failure fallback for a local provider serving in a
  primary set: when the local runtime fails to start, the request falls to the
  next provider in the set. The locus gating on this behavior is removed; the
  behavior itself is the set's built-in failover for a local entry, not a
  mode-gated feature.
- Remove dead surfaces: `agent.currentLocusMode()` (defined, never called) and the
  stale `local_primary|local_only` error/help texts (moot on removal).
- Update docs: rewrite the maintained docs to describe routing without locus;
  delete the locus-only historical docs.

## Non-goals

- No replacement knob of any kind — no `cloud_fallback` boolean, no tier-preference
  setting, no per-task fallback field. If someone later wants the open runtime as a
  last-resort primary entry, that is a future extension of the provider-set
  configuration, not part of this effort.
- No changes to the `TaskAssignment` schema, destinations, quality tiers, or
  primary/secondary provider-set semantics.
- No changes to open-runtime management (llama_server discovery, download,
  readiness) beyond removing locus reads.
- No behavioral change for existing cloud-primary or open-only users beyond the
  removal of the mode itself: both express their preference through the primary
  provider set and task assignments, which they already configure.

## Constraints

- **Wire compatibility.** `locus_mode` is proto field 8 in `UpdateConfigRequest`,
  field 11 in `GetConfigResponse`, and field 1 in `ConfigSnapshot`
  (`source/proto/agent.proto`). Remove the fields and **reserve the field numbers**
  in each message so they are never silently reused. Regenerate with the pinned
  toolchain (protoc-gen-go v1.36.11, protoc-gen-go-grpc v1.6.2, protoc v7.34.1,
  `--proto_path=proto`) to keep the generated diff minimal.
- **Config compatibility.** Existing configs on disk carry `locus_mode` (the
  user's own is `cloud_only`; legacy values `local_primary`/`local_only` also
  exist in the wild). Removal must not break loading old config files: keep a
  tolerated-and-ignored legacy key path (precedent: `applyLegacyLocalKeys`)
  that drops the key with a deprecation warning rather than failing or
  persisting it back.
- **Generated code.** `agentclient` and server proto structs lose their
  `LocusMode` fields; every compile-site reference is removed in the same change.
- **Tests.** Existing tests that pin locus behavior (locus resolve, config
  watcher locus delivery, wizard mode gating, managedrouting developer
  preference, modelwindow metering, visioninspect gating, runner fallback)
  are rewritten to pin the post-removal behavior, not deleted wholesale —
  the underlying behaviors (local placement, window metering, vision
  failover) still need coverage.
- **Docs.** `docs/features/cloud-routing.md`, `docs/agent/dispatch-engine/design.md`,
  `docs/agent/self-dev.md`, `docs/agent/session-model.md`, and
  `docs/features/setup-wizard/README.md` are rewritten; purely historical
  locus documents are removed.

## Decisions

### Decision 1 — How does Primary resolve its tier after removal?

**Chosen: full removal; the primary provider set is the answer.** Primary
resolves strictly by the configured ordered provider set, which may mix cloud
profiles and the local runtime. No tier-preference mode or knob remains.
Open-only users express their preference by placing the open runtime in the
primary set and assigning local-first tasks as they like; cloud-only users
configure only cloud profiles.

| Option | Behavior | Assessment |
|---|---|---|
| Full removal (chosen) | Provider set + task assignments decide; no mode | Retires the redundant governor; matches the routing system's existing semantics |
| Two-value cloud-first/local-first knob | Renames the mode to a boolean | Rejected: renames rather than retires; keeps every consumer site |
| Per-task fallback field in `TaskAssignment` | Each task opts in/out of cross-tier fallback | Rejected: the primary set's chain already encodes fallback order per configuration |

### Decision 2 — What happens to the local→cloud startup fallback?

**Chosen: keep the behavior, remove the locus gating.** When a local provider
serving in a primary set fails to start (e.g. llama-server binary missing), the
request falls to the next provider in the set — normally a cloud profile. This
is one viable path given Decision 1: the primary set's fallback chain is the
single failure mechanism, and a local entry in that set must fail over like any
other entry. The locus condition on the existing `startupFallback` wrapper
(`CrossAllowed && Preferred==Local && Fallback==Cloud`) is deleted; the wrapper
is retained only as the implementation of "fall to the next provider on local
startup failure."

### Decision 3 — How are existing `locus_mode` config values handled?

**Chosen: tolerate and ignore with a warning.** The config loader keeps a
legacy-key stub that accepts `locus_mode` (and the legacy `local_*` spellings),
drops the value, logs a one-line deprecation notice, and never persists it
back. This is one viable path: hard-failing would break every existing
installation on upgrade, and silently persisting would keep the dead key alive
in config files forever. The stub follows the existing `applyLegacyLocalKeys`
precedent and can itself be removed in a later release once the migration window
has passed.

## Audit basis

This spec is grounded in two completed read-only audits whose full consumer
maps (file:line references with verbatim excerpts) were reported in
conversation on 2026-12-23: the server-side locus audit (routing engine,
cmd/cercano, pkg, proto, setupstate, config) and the client-side audit (CLI
TUI, wizard, slash commands, docs). Key verified surfaces:

- `internal/locus/locus.go` — mode constants, `Main()`/`Coproc()` resolutions,
  `ParseMode` (dead-name bug in error text).
- `internal/dispatch/engine.go` — `modeFn`, `routingSnapshot()` mode override,
  `resolve()`, `startupFallback` wrapper.
- `internal/dispatch/startup_fallback.go` — the local→cloud wrap condition.
- `internal/inference/router.go` — `Tiers.Mode`, `Select(mode, role)`,
  `SelectDestination` `*_only` cross-tier vetoes.
- `internal/runner/core.go` — `startFields["locus_mode"]`, fallback target from
  `mode.Main()`, `"Locus: "` error path.
- `internal/managedrouting/selection.go`, `internal/modelwindow/modelwindow.go`,
  `internal/visioninspect/locus.go` — locality gating reads.
- `internal/agent/agent.go` — dead `currentLocusMode()` surface.
- `cmd/cercano/main.go`, `development_host_production.go`,
  `production_composition.go`, `production_recap_route.go` — validation and
  wiring seams.
- `pkg/config/config.go`, `pkg/config/setup_reset.go` — key, default, legacy
  normalization, reset list.
- `pkg/proto/agent.proto` + generated `agent.pb.go`, `pkg/agentclient/client.go`,
  `pkg/setupstate/state.go` — transport and persistence.
- `clients/cli/internal/wizard/wizard.go`, `clients/cli/internal/slash/locus.go`
  — wizard gating and the `/locus` command.
- Docs: `docs/features/cloud-routing.md`, `docs/agent/dispatch-engine/design.md`,
  `docs/agent/self-dev.md`, `docs/agent/session-model.md`,
  `docs/features/setup-wizard/README.md`, plus locus-only historical docs.
