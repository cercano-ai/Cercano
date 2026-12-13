# Provider Plugin System — Execution Plan

Working repo: `/Users/bryancostanich/git_repos/cercano-ai/Cercano`
Base: new branch off latest `main`, merging `feat/google-workspace-oauth-foundation`.
Spec: `efforts/provider-plugin-system/spec.md` (approved).

Standing rules for every phase:
- No push, no landing to `main`, no live-account testing, no default activation.
  Those are separately human-gated.
- Every phase ends with a local checkpoint commit on the plugin branch.
- Every phase with production code gets an independent review of its slice
  before its checkpoint is counted done.
- Test tier per change: focused package tests + race for touched Go packages;
  no full end-to-end suite for internal changes.
- Google evidence ledgers and hash pins are reconciled deliberately when the
  merge touches them; never wholesale-regenerated.

---

## Phase 0 — Branch and merge (foundation)

- [ ] Create a git worktree + branch (`feat/provider-plugin-system`) from latest
      `main`.
- [ ] Merge `feat/google-workspace-oauth-foundation` into it. Conflicts are
      expected to concentrate in the audited host files: production
      composition (`cmd/cercano/production_composition.go`, `google.go`),
      server lifecycle (`internal/server/server.go`, `shutdown.go`, `google.go`,
      `google_rpc.go`), config (`pkg/config/config.go`, `google.go`), proto +
      generated bindings, and CLI UI (`settings_build.go`,
      `google_account_modal.go`).
- [ ] Reconcile Google evidence hash pins that referenced the old branch
      history; run the support-ceiling drift tests and fix pin references, not
      the underlying committed evidence.
- [ ] Verification gate: merged tree builds; targeted offline Google suites
      pass — `go test` for `./internal/googleworkspace`,
      `./internal/hostsvc/credentials`, `./internal/mcp_host`,
      `./internal/filelock`, `./pkg/config`, `./internal/server` (Google run
      selector), `./pkg/agentclient` — plus `go vet` for the same set, all with
      `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`.
- [ ] Checkpoint + independent review of the merge reconciliation.

## Phase 1 — Manifest, installer, config namespace

- [ ] Define the plugin manifest format (id, version, capability flags,
      config schema, scope declarations, tool-runtime descriptor, account
      surface descriptor, reserved provenance/signature fields). Format
      YAML, strict fail-closed parsing, unknown-field rejection.
- [ ] On-disk layout under an operator-declared plugin root; installer that
      validates manifest + layout before a plugin becomes visible. Install
      never enables.
- [ ] Generic plugin config namespace in `pkg/config`, modeled on
      `GoogleWorkspaceConfig.SetupIssue()` semantics: per-plugin validated
      fields, fail-closed `setup-required` state, no reflected config values
      in errors.
- [ ] Plugin registry (id → manifest, installed/verified status); no runtime
      start yet.
- [ ] Tests: manifest validation (malformed, unknown fields, invalid ids),
      installer layout checks, config fail-closed cases, drift checks for
      installed manifests.
- [ ] Checkpoint + independent review.

## Phase 2 — Private child runtime generalization

- [ ] Generalize `internal/mcp_host/private_unix.go`, `private_http.go`,
      `private_catalog.go` behind a provider-neutral namespace: a
      plugin-owned private child launched with inherited listener fd 3,
      readiness fd 4 (`READY\n`), owner-liveness fd 5, scrubbed environment,
      clean working directory, identity-checked cleanup.
- [ ] Generalize the per-request credential admission channel: the host
      resolver admits identity/grants/expiry from one snapshot at request
      time; the child never receives refresh credentials, env, or args.
- [ ] Registration of plugin tools into the single permission-gated registry
      as ordinary `PermW`/`OriginMCP` entries — permission prompts,
      allowlists, and deny-before-dispatch apply unchanged.
- [ ] Plugin lifecycle: explicit enable → start (catalog attach, readiness),
      disable → fence + drain + cleanup, no automatic restart, no mutation
      replay. Reuse the Google lifecycle fencing semantics
      (`googleworkspace.Lifecycle` → generalized).
- [ ] Tests: port the Google private-runtime test patterns — lifecycle
      fencing, no-replay for ambiguous writes, disconnect drain, cached
      stale-handle rejection, child-death handling — parameterized by plugin.
- [ ] Checkpoint + independent review.

## Phase 3 — Generic account surface (RPC + UI)

- [ ] Proto: parameterized `ConnectProvider`, `GetProviderStatus`,
      `DisconnectProvider` messages over a provider id, with a status
      vocabulary (setup-required / authorizing / connected / disconnected /
      insufficient-grant / storage-unavailable / reauthentication-required)
      mapped from provider lifecycle states. Generated bindings only — no
      hand edits.
- [ ] Server handlers: `beginOrdinaryServiceWork` admission, loopback-only
      connect topology generalized from the Google peer check, credential-
      free wire messages (no config values or raw transport errors), stale
      attempt cancellation.
- [ ] `pkg/agentclient` wrappers for the generic RPCs.
- [ ] CLI UI: data-driven settings section + account modal rendered from the
      manifest (labels, status states, connect/reconnect/disconnect actions,
      cancellation, stale-attempt rejection). Keep the Google section's
      layout constraints (narrow-width regressions were a real bug class).
- [ ] Tests: RPC fixtures with fake providers (connect, status, disconnect,
      stale attempts, non-loopback refusal), CLI UI tests including
      narrow-width layout, Google's own flows as fixtures.
- [ ] Checkpoint + independent review.

## Phase 4 — Google port onto the framework

- [ ] Port Google to a manifest: config namespace, scope declarations, tool
      policy/runtime descriptor, account surface entries.
- [ ] Google's credential authority (OAuth manager, keychain store, revision-
      fenced coordination, refresh) stays host-side and becomes the provider
      implementation behind the framework's credential interface. Host
      ownership invariants are unchanged.
- [ ] Google's tool runtime attaches through the generalized private child;
      its RPC/UI surfaces route through the generic account RPC and
      data-driven UI. Acceptance: Google works with no Google-specific host
      code outside the provider implementation and manifest.
- [ ] Existing Google acceptance tests must pass in their fixture form on the
      ported path; failures indicate framework gaps, not test changes.
- [ ] Evidence ledgers updated to describe the framework path with historical
      results marked superseded where applicable.
- [ ] Checkpoint + independent review.

## Phase 5 — Signed repo pipeline: interface design (release-gated)

- [ ] Design and document the manifest signature verification and
      fetch/pin/lock protocol against a pinned trust root; reserve the
      manifest fields so enforcement is additive and non-breaking.
- [ ] No v0.1 enforcement, no network surface. Documented design + fields only.
- [ ] Checkpoint (docs + manifest field reservation).

## Phase 6 — Framework acceptance

- [ ] Offline acceptance matrix over the framework + Google provider,
      mirroring the Google discipline: fixture OAuth flows, synthetic
      final-HTTPS seams, permission denial before dispatch, approved
      dispatch, ambiguous-failure no-replay, disconnect fencing, generation
      drain, stale-handle rejection, install-does-not-enable, fail-closed
      setup states.
- [ ] Sequential offline runs (normal + race) of the affected Go packages;
      `go vet`; `git diff --check`.
- [ ] Documentation: plugin-system feature doc (developer guide: manifest
      format, install, lifecycle) reconciled with the Google evidence
      ledgers.
- [ ] Final checkpoint. Explicitly recorded gates NOT claimed: live-account
      testing, release, distribution, default activation, repo-signature
      enforcement.

---

## Risks / watch items

- **Merge conflict size** is the largest unknown; the Google branch is far ahead
  of its fork point. Mitigation: conflicts are concentrated in the audited
  files, and the seams audit gives us file:line knowledge of both sides.
- **UI layout regressions** (settings ordering, narrow widths) are a known bug
  class; carry the Google narrow-width regression tests forward to the generic
  UI.
- **Scope creep in the account RPC vocabulary**: keep v1 to the states Google
  already needs; add states only when a second provider demands them.
- **A second provider must not be invented to validate the interface.** The
  framework's acceptance is Google working through it, plus fixture
  providers in tests — not a straw-man plugin.
