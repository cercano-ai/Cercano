# Provider Plugin System

## Problem / Motivation

Cercano has exactly two extension surfaces today, and both are narrow:

- **Skills** (`plugins/skills`, loaded by `internal/skills`) are single files of
  prompt text. They cannot add code, tools, config, or account connections.
- **MCP servers** (`internal/mcp_host`, configured in `mcp.yaml`) add tools, but
  have no credential authority, no account surface, and no config namespace of
  their own.

The Google Workspace integration proved by construction what a *real* provider
integration requires: a config namespace with fail-closed validation, an OAuth
credential authority over the OS keychain with revision-fenced coordination, a
private child tool runtime with host-injected short-lived credentials, three
hand-written proto RPCs, hand-built CLI settings/modal UI, explicit server
lifecycle wiring, and careful composition ordering. Every one of those pieces
was hand-wired per provider. A second provider (Slack, GitHub, Outlook, …)
would repeat all of it.

This effort turns that hand-wired shape into a **provider plugin framework**: a
manifest-described, installable integration that plugs into generic host
surfaces — config, credentials, account connection, tool runtime, and UI — so
that future providers need no host code changes.

## Goals

1. **A plugin manager and provider interface** on a dedicated branch, covering
   install → verify → enable → start → status → disable → drain → uninstall,
   with host-enforced lifecycle fencing (never plugin-enforced).
2. **A manifest format** describing a plugin: id, version, capability flags
   (`account-connection`, `tools`), config schema, scope declarations, tool
   runtime descriptor, and reserved provenance/signature fields.
3. **A host-owned private child runtime** as the single process model for
   plugin tools, generalized from the proven Google `private_unix` /
   `private_http` / `private_catalog` layers.
4. **A generic account surface**: one parameterized connect/status/disconnect
   RPC set over a provider id, plus data-driven settings-section and account
   modal UI rendered from the manifest — no per-provider proto or compiled UI.
5. **Host-mediated credentials**: the host owns the credential store and token
   refresh; plugins receive only short-lived access tokens at request
   admission.
6. **Google Workspace as the first real provider**, ported onto the framework,
   validating the full interface end-to-end.
7. **Local install in v0.1** (operator-declared directory), with the signed
   repo-fetch pipeline designed for from day one so it can be added without a
   format break.

## Non-Goals

- **No in-process Go plugin loading.** Go's `buildmode=plugin` requires exact
  toolchain/dependency parity with the host binary; it is impractical for
  published plugins and incompatible with the trusted-composition model.
- **No v0.1 repo fetch, signature verification, or trust-root enforcement.**
  The manifest reserves the fields; enforcement is a release-gated follow-up.
- **No landing to `main`.** This effort builds on a dedicated branch; landing
  and any live activation remain separately human-gated (per the Google
  integration's Phase 10 gates).
- **No rework of skills or `mcp.yaml` MCP configuration.** Those surfaces stay
  as they are.
- **No third-party plugin ecosystem in v0.1.** The trust design for published
  plugins is deliberately deferred until there are published artifacts.

## Constraints (security and compatibility invariants)

These are settled rules the framework must preserve, not choices to re-open:

- **Host owns credentials.** Refresh tokens never leave the host credential
  store. A plugin child receives short-lived access tokens injected at request
  admission only — never via env, args, or config (all of which are logged or
  persisted).
- **Install never enables.** A newly installed or unconfigured plugin reports
  `setup-required` and exposes no tools, mirroring the Google lifecycle.
- **Composition ordering.** The final dispatch/capability registry is
  installed *before* any provider initializes (the stale-registry defect the
  Google work found and fixed); provider lifecycle is fenced and drained
  before the secrets store closes on shutdown.
- **Connection ≠ authorization.** A connected account never implies permission
  to act; plugin tools register as ordinary `PermW`/`OriginMCP` entries in the
  single permission-gated registry, so prompts, allowlists, and
  deny-before-dispatch apply unchanged.
- **Fail-closed everywhere.** Missing/invalid manifest fields, unknown config,
  missing scopes, unsafe authority roots, and unsupported platforms (e.g.
  Windows private coordination) fail closed with `setup-required`/`unavailable`
  states, never with silent degradation.
- **Loopback-only connect topology.** The generic account RPC enforces the same
  local-peer evidence rule the Google RPCs enforce; forwarded loopback
  connections remain indistinguishable and are treated as desktop-local only
  under the same documented caveat.
- **Evidence ledgers survive.** The Google branch's committed hash pins and
  drift tests must still resolve after the merge; reconciliation is deliberate,
  not a wholesale regeneration (see Decision 1).
- **No new wall-clock or persistence authority for plugins.** The private
  channel and admission metadata carry identity, grants, and expiry from one
  admitted snapshot — the plugin cannot amplify them.

## Decisions

### Decision 1 — Where the framework lives and how Google arrives

Decision: build on a new branch off latest `main`, merging the Google feature
branch in, or base the branch on the Google worktree?

The Google code lives only on `feat/google-workspace-oauth-foundation`, which
forked from an older `main`. The framework must exist on a branch that also
contains the real consumer, but must track latest `main`.

| Axis | New branch off latest main + merge Google | Base off the Google worktree branch | Build on main + synthetic provider |
|---|---|---|---|
| Cost | One bounded merge; conflicts concentrated in the ~8 audited host files | Zero merge now; full old-vs-new-main reconciliation deferred to landing, discovered at the worst time | Host work only, but with a fixture consumer whose realism must be manufactured |
| Risk | Conflicts loud and immediate; hash pins resolve in history | Deferred merge risk; branch drifts further from main | Interface designed without its hardest consumer |
| Reward | Framework built against the reconciled real result; Google validates the interface end-to-end; landing later is a normal merge | — | Capability visible on main sooner, but unproven |
| Side effects | Branch carries Google's long history (acceptable) | — | Delays the Google port indefinitely |

**Chosen: new branch off latest `main`, merge
`feat/google-workspace-oauth-foundation` into it.** Fresh-porting the Google
files was rejected because it would break all committed evidence hash pins and
create a second avoidable acceptance burden. The user directed that the work
definitely not happen directly on `main`.

### Decision 2 — v0.1 distribution and trust model

Decision: how do plugins get installed and trusted in the first release?

| Axis | Operator-declared local install (v0.1) | Full signed repo-fetch pipeline (v0.1) |
|---|---|---|
| Cost | Manifest, on-disk layout, installer, drift checks (~1–2k lines); no network or crypto | Everything left, plus signatures, trust root, fetch/pin/lock (~2–4k more lines) |
| Risk | Low; bounded operator trust decision | High; premature trust design locks in before any published artifacts exist |
| Reward | Loadable plugins end-to-end now; provenance fields reserved so repo pipeline is additive | Complete story with zero publishers to validate it |
| Side effects | No new network surface | New attack surface before the framework has users |

**Chosen: operator-declared local install for v0.1**, manifest carrying reserved
provenance/signature fields. **The signed repo install pipeline is a release
requirement** (user direction): its design — manifest signature verification
against a pinned trust root, fetch/pin/lock protocol — is part of this effort's
interface design even though enforcement ships later.

### Decision 3 — Plugin process model

Decision: what process do plugin tools run in?

| Axis | Host-owned private child (generalized Google pattern) | Plain stdio MCP server (existing `mcp_host`) |
|---|---|---|
| Cost | Moderate refactor of proven `private_*` layers behind a neutral namespace | Near zero for tool-only plugins |
| Risk | Proven pattern; parameterization is names/roots | Token delivery over stdio violates the no-credentials-in-env/args rule; no per-request admission channel |
| Reward | One runtime model for all plugins; account-capable and tool-only alike | Trivial tool-only support |
| Side effects | Slightly more ceremony for tool-only plugins | Two runtime models; interface splits at the account seam |

**Chosen: host-owned private child as the single model** (inherited Unix
listener fd 3, readiness fd 4, owner-liveness fd 5, host-injected per-request
credential admission). Tool-only plugins simply never use the credential
channel.

### Decision 4 — Generic account surface in v1

Decision: is the generic account-connect RPC/UI in the first milestone or
deferred?

| Axis | Include in v1 | Defer; v1 = config + tools |
|---|---|---|
| Cost | Generic RPC + status vocabulary + data-driven settings/modal (~1–2k lines UI, the largest novel piece) | Small v1 |
| Risk | Most novel host surface; mitigated by copying the Google-shaped reference | Silent core-purpose gap; account work deferred with no consumer pressure |
| Reward | Google port validates the full interface; framework can host any real provider | Faster tool-plugin demo |
| Side effects | Bigger milestone; phased so config/tools land first | Abstraction-without-its-consumer failure mode |

**Chosen: include the generic account surface in v1**, as its own phase after
the config/tools milestone, so a working checkpoint exists even if the UI phase
needs rework.

## Acceptance shape (summary; details live in plan.md)

- Offline acceptance for the framework mirrors the Google discipline: fixture
  OAuth flows, synthetic final-HTTPS seams, permission denial/approval through
  the real tool loop, no-replay for ambiguous writes, disconnect fencing,
  generation drain, and drift-checked manifests.
- The Google port is accepted by the framework's acceptance tests passing
  against it, without host code edits specific to Google beyond what the
  manifest declares.
- No live-account or release acceptance is claimed by this effort.
