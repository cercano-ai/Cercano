# Google Workspace broad read/write execution plan

## Approval handoff

This main-worktree plan repairs the approval tool's path resolution. The approved scope is spec.md alongside this file. Execute in `.google-workspace-oauth` on the existing feature branch, not main. Preserve the feature-worktree plan's historical Phases 1–5 and detailed evidence; they describe completed bounded milestones, not broad-product completion. The revised detailed phases already reside in that feature plan. Do not repeat the original foundation implementation or ask again whether broad read/write support is wanted.

## Phase 6 — Complete coverage map

- [ ] Read repository instructions and obtain delegated Git inventory of the feature worktree: full branch/SHA, dirty paths and unrelated changes.
- [ ] Reconcile these approved planning documents with the detailed feature-worktree spec/plan without losing historical checkpoints; checkpoint only declared planning paths.
- [ ] Enumerate pinned upstream tools with explicit dispositions. Map exact and dynamic scopes, cross-service dependencies, methods/destinations, media/export behavior and send/share/delete/overwrite semantics for Gmail, Calendar, Drive, Docs, Sheets, Tasks and Slides.
- [ ] Inventory wider upstream services without implicitly approving administration or impersonation. Verify classifications with primary evidence or mark unknown; draft the upfront consent union without live activation.
- [ ] Add inventory/policy drift checks and a concrete implementation checklist, obtain independent review and checkpoint.

Primary files: docs/google-workspace-scope-inventory.md, strict policy/test inventory, pinned source inspection records. Acceptance: complete dispositions and explicit fail-closed mapping, not implied runtime support.

## Phase 7 — Strict tool expansion

- [ ] Reverify preparation and existing strict sample baseline.
- [ ] Extend reusable request-bound service construction and explicit resource-only registration, excluding upstream global startup and all alternate credential/login/refresh/store paths.
- [ ] Implement and verify Tasks and Calendar reads/writes through actual upstream tools.
- [ ] Implement and verify Drive, Docs, Sheets and Slides reads/writes, including reviewed cross-service/media/export dependencies; explicitly document exclusions.
- [ ] Implement and verify Gmail reads, drafts, sends and message-management actions using fake resources.
- [ ] For each supported service test policy/schema injection, insufficient grants, identity mismatch, expiry, method/destination restrictions, 401/403, cancellation, redaction and alternate-auth exclusion.
- [ ] Test ambiguous write failures without retry/replay, and preserve ordinary MCP permission classification.
- [ ] Independently review and checkpoint each solved slice; resolve consequential architecture choices with the user rather than relaxing security.

Primary files: source/server/integrations/google_workspace adapter, workspace_app.py, patches/preparation, policy and strict tests. Delegate bounded disjoint edits; serialize shared Python runtime preparation and acceptance.

## Phase 8 — Broad offline application acceptance

- [ ] Extend actual client/lifecycle/registry/tool-loop integration with representative reads/writes across seven apps and actual strict upstream implementations.
- [ ] Demonstrate permission denial makes no resource action and approval permits the intended action. Use synthetic sends/shares/deletes/overwrites only.
- [ ] Verify refresh/revision fencing, reconnect/disconnect, child exit, cancellation and stale handles across the expanded catalog without mutation replay.
- [ ] Check truthful readiness, redaction, subprocess compatibility and affected interface compatibility.
- [ ] Run sequential strict/preparation/cold and opted-in integration checks, affected Go normal/race suites and vet; record exact commands/skips.
- [ ] Independently review, reproduce/fix defects, checkpoint regressions, and reconcile evidence with residual scheduling/platform limitations.

Primary files: server/google_acceptance_test.go, googleworkspace integration and MCP catalog tests, verification/google-workspace-private fixtures, CLI state tests as affected. Bounded tests do not establish universal persistence absence or exhaustive race safety.

## Phase 9 — Strict runtime packaging

- [ ] Inspect repository runtime/release packaging conventions; identify a bounded artifact layout. Escalate genuinely new distribution/trust architecture decisions before implementation.
- [ ] Build a pinned strict artifact containing reviewed adaptation, policy resources and entry point with provenance/dependency/license records.
- [ ] Install into an isolated environment and verify execution/resource loading without source checkout or scratch paths.
- [ ] Wire trusted packaged runtime resolution and explicit supported policy into composition while retaining default-disabled live behavior and setup-required states.
- [ ] Exercise installed private-host startup, discovery, representative fake-resource reads/writes, cancellation, owner exit and cleanup.
- [ ] Independently review packaging/maintenance and update setup, support inventory, limitations and provisional release-readiness docs.
- [ ] Checkpoint reviewed deliverables; report exact branch/SHA/worktree state and remaining offline/native/live gates. Do not push or land.

Primary files: integration packaging/build scripts, release bootstrap/manifest, provenance checks and verification docs/tests. Unchanged-upstream wheel evidence is separate. Native platform and durable restart gaps stay explicit.

## Phase 10 — Separately authorized live/release gates

- [ ] Approve exact supported feature and upfront scope inventory.
- [ ] Supply genuine Cercano desktop registration and consent/test-user setup.
- [ ] Assess complete data flow, provider/storage disclosures, Google verification, security assessment and Limited Use requirements.
- [ ] Authorize designated live accounts/resources and representative read/write operations explicitly.
- [ ] Verify native storage/browser/platform behavior, durable restart, expiry/revocation and disconnect.
- [ ] Complete packaging/platform/release acceptance and obtain release approval.

These gates cannot be marked complete offline. Missing registration does not stop independent work in Phases 6–9. No system-wide installation, paid services, real account access, activation, push or landing is authorized by this plan.

## Execution discipline

Use executing-plans protocol after approval. Preserve unrelated changes; checkpoint reviewed solved units. Distinguish historical evidence from new results. Shared prepared runtime tasks run sequentially. Keep the user informed at phase boundaries. Stop only for a required external permission/resource or consequential unresolved design choice, not to re-ask the settled broad read/write direction.
