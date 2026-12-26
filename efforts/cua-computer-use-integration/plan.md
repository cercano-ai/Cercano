# Shared desktop broker and computer-use integration

Revised at the user's direction: develop independent computer-use components from main without waiting for feat/client-workspace-execution. Phases 1–7 deliver a separately verifiable local component milestone. Phases 8–9 integrate conversation-driven execution using the existing execution-location foundation and complete end-to-end acceptance. Task checkboxes below record progress; historical trials are feasibility evidence, not completion of these gates.

## Platform sequencing — macOS first

The user's existing direction is to get computer use working on macOS first. Implement and verify the local macOS broker, private Cua backend and local consumers before undertaking Windows-specific implementation or native testing. Preserve shared Go/C# contracts and platform boundaries, but defer Windows-specific investigation, adapters, packaging and acceptance. A Windows runner is not a prerequisite or blocker for macOS work. Combined macOS/Windows tasks below are sequenced macOS first; their Windows portions remain deferred, not passed. Report the macOS milestone separately from eventual cross-platform and conversation-routing acceptance. This records the existing priority, not a new architecture choice or authorization to weaken security.

macOS and Windows remain eventual platform targets; Linux production support and the full Avalonia application are excluded. Do not introduce a temporary model-driven host-local tool path, parallel remote router, or client-to-host forwarding bypass. Local direct consumers are explicitly local, separately authorized clients—not simulated host authority.

Independent development uses a linked worktree based on verified main. Routing integration later uses a worktree based on the verified execution-location foundation, incorporating the independent component through reviewed integration. Preserve existing work and evidence. No pushing, landing, rewriting the foundation, live-environment installation, OS permission changes, or uncontrolled desktop interaction is authorized by this plan. Checkpoint solved units; record exact test commands, results and limitations. Escalate genuine architecture/security choices before implementing them.

## Progress as of 2026-11-30

Evidence through `cff39ab9091a` on `feat/computer-use-components`. `[x]` means the stated task is complete; `[~]` means part is implemented or tested, with work remaining; `[ ]` means the gate is still open. Neither the local macOS milestone nor conversation-driven acceptance has passed.

| Area | What the evidence supports | What remains open |
|---|---|---|
| Contract and clients (Phases 2, 5) | The development bindings build in Go and C#. Two generated clients on macOS Unix sockets, using test-provided identities and grants, received distinct results for the same operation ID. The surviving client continued after the first exited and the test explicitly detached it. | Integrated CLI onboarding, real grants, native authenticated Go/.NET interoperability, and disconnect recovery. The development fingerprint detects differing definitions; it does not prove compatibility between released clients. |
| Broker (Phase 3) | Process-local tests cover lease expiry, cancellation, duplicate suppression and late-result rejection. Cancelling an operation does not declare a still-running backend call stopped. | Protected endpoints, authoritative enrollment and revocation records, selected-desktop validation, and recovery without replay after a process restart. |
| Screenshots and input (Phase 4) | With registration enabled, a successfully stored observation can supply one capture for its originating attachment. The broker rejects it at **20 seconds from dispatch start**, or earlier on invalidation. A registration refusal does not lose the observation. Ten race-enabled test runs covered the broker, bridge and service after this change. | Registration is not permission to click. Click and typing request builders exist, but there is no production input route. Native target and coordinate validation, operation approval and delivery verification remain open. |
| Platform and release (Phases 4, 6–9) | A disposable native observation trial passed. The three recorded native macOS .NET TLS trials all exited unsuccessfully; the last emitted a completion marker but did not confirm process cleanup. | No native TLS acceptance or demonstrated crash fix. Helper provenance, signed-package permission attribution and install/upgrade/uninstall are unverified. Windows is deferred. No selected-machine conversation or vision-routing acceptance is claimed. |

**Release decision pending:** If a previously paired client loses its private key, the current rule is to refuse access, not silently replace the key or restore grants. Deferring recovery is the recommendation, **not an approved release decision**. An alternative would require explicit local retirement of the old pairing, fresh pairing and new desktop permissions.

See [component evidence and outstanding work](local-progress.md), [native TLS trial records](tls-native-trial.md), and [local authentication decisions](local-auth-direction.md). Phase 7 checkboxes track acceptance of the assembled component; earlier component test passes are not final acceptance runs.

## Phase 1 — Independent foundation and interface boundaries

Objective: establish the independent component's implementation boundaries without making unfinished execution-location work a prerequisite. Files: this effort; source/server/go.mod; source/clients/cli/go.mod; source/proto/generate.sh; source/server/Makefile; release/homebrew, release/chocolatey and their referenced workflows. Read efforts/client-side-tool-execution/spec.md and plan.md for interface alignment only. Tests: bounded relevant module baselines; no live desktop actions.

- [x] Verify main HEAD, working-tree state and applicable instructions through delegated inspection; establish an independent implementation worktree carrying approved planning documents
- [x] Inventory the intended execution-location interfaces read-only and record the future adapter boundary, distinguishing planned from implemented behavior
- [x] Separate broker-local client/session identities and operation records from future authenticated executor/conversation bindings
- [x] Identify integration-specific prerequisites without requiring unrelated workspace routing tasks to finish
- [x] Inspect shared-package dependency manifests and install/update/uninstall machinery; reuse existing conventions
- [x] Establish independent module placement, proto generation, Go/C# bindings and minimal .NET consumer layout
- [~] Specify local authenticated transport, desktop-session discovery, credential storage and endpoint protection on macOS and Windows
- [~] Specify bounded retention, acknowledgement, crash recovery, client-loss handling, control-lease expiry and idle shutdown
- [~] Present unresolved material choices for approval and record concrete implementation/test paths
- [x] Record targeted baseline commands and distinguish pre-existing failures from new work

## Phase 2 — Independent contract and development compatibility

Objective: establish a client-neutral broker API and explicit future executor adapter seam. Files: independent module/proto locations selected in Phase 1; shared generation entry points; Go/C# bindings and contract tests. Tests: reproducible generation, both consumer builds, serialization, negotiation, and rejection of incompatible or unauthorized requests.

- [~] Define typed readiness, permissions, desktop/session identity, observations, captures, actions and outcomes
- [~] Define authenticated local attachment, attributable operations, leases, cancellation, retained status and reconciliation
- [ ] Define the later executor/conversation binding interface without treating caller-provided identity labels as authority
- [ ] Keep local direct consumers separate from conversation-driven invocation; reject unsupported invocation paths
- [~] Separate request acceptance, input delivery, verified effect, refusal and unknown/interrupted outcomes
- [x] Generate Go and C# bindings reproducibly and compile both consumers
- [~] Implement unstable development mode, deterministic contract fingerprint, build identity and capability handshake
- [~] Reject incompatible attachments without killing or replacing another client's active broker
- [x] Document fingerprint limitations and the stable-version-1 gate before independent client releases

## Phase 3 — Broker lifecycle, local authorization and coordination

Objective: implement one independently owned broker per user/interactive desktop session, testable without any remote executor. Files: component core, local transport, authorization, discovery, lifecycle and operation-record packages selected in Phase 1. Tests: unit/process integration with a fake desktop backend; no real desktop input. Mock executor bindings do not establish remote security.

- [~] Implement protected endpoints, authenticated attachments, session identity and single-launch coordination
- [~] Implement lifecycle independent of the launching client and bounded idle shutdown
- [~] Enforce local client/session ownership and explicit desktop grants distinct from workspace consent and operation approvals
- [ ] Implement binding-validation hooks for later trusted executor/conversation authorization, rejecting unauthenticated claims
- [~] Implement bounded control leases across action sequences and explicit contention responses
- [~] Isolate observations, screenshots and results across authorized local clients and operation scopes
- [~] Implement broker-local operation records, acknowledgements, bounded retention and duplicate suppression
- [~] Implement honest cancellation, lease expiry, detach, restart and unknown-outcome handling
- [~] Test simultaneous startup, first-launcher exit, unauthorized/stale attachments, substitution, lost acknowledgements and crash uncertainty
- [ ] Conduct adversarial local security review before enabling a real backend

## Phase 4 — Private Cua backend and platform feasibility

Objective: implement replaceable desktop behavior and prove required platform/signing feasibility early. Files: backend interface, Cua adapter, supervisor, platform modules and packaging/signing definitions identified in Phase 1. Tests: fixtures and fake subprocesses first; bounded disposable trials only in authorized macOS/Windows environments.

- [~] Define backend interfaces and normalized outcomes without exposing Cua syntax or result formats to clients
- [ ] Verify pinned platform artifacts, source correspondence/provenance, licenses/notices and optional-component exclusions
- [~] Implement private helper supervision, endpoint isolation, session lifecycle, version checks and failure reporting
- [~] Disable and verify independent telemetry and update behavior
- [~] Implement reviewed observation, accessibility, pixel, keyboard and explicit foreground operations
- [~] Preserve capture identity, coordinate frame, dimensions, scale and delivery-route evidence; reject stale/invalid targets. The local Cua bridge projects a bounded in-process screenshot candidate directly from the decoded observation and exact resolved request. After payload publication, the broker can register this evidence privately for the ticket attachment until 20 seconds from dispatch start, subject to earlier invalidation. Rejection leaves the observation intact. This does not establish an actionable frame, current native target or production click authority.
- [ ] Implement permission/readiness checks and explicit unsupported Linux behavior
- [ ] Prove signed macOS launch-path permission attribution and Windows user/session/privilege boundaries in approved environments
- [~] Test helper crashes and refused/unverifiable outcomes without claiming input stopped or succeeded
- [ ] Return material platform or packaging feasibility failures for review rather than invent a bypass

## Phase 5 — Direct local CLI and .NET consumers

Objective: make both client technologies use the shared component independently of host conversation routing. Files: source/clients/cli local integration, generated Go/C# clients, minimal .NET harness, broker integration fixtures and local UI tests. Tests: fake-broker integration, actual local two-client process tests and permission/status presentation; authorized desktop actions only on disposable surfaces.

- [ ] Implement CLI broker dependency discovery, authenticated attachment, readiness and permission onboarding
- [ ] Expose visible active-control status and stop requests for direct local use
- [~] Provide a bounded explicit-local consumer/test surface; do not register a temporary model-driven host-local fallback
- [~] Implement the minimal .NET consumer against the same generated contract without duplicating policy or Cua logic
- [~] Verify CLI/.NET coexistence, contention, isolated grants/results and first-client exit
- [~] Verify local screenshot bytes and capture metadata with payload bounds and sensitive-log protections
- [~] Test denied/revoked local grants, client loss, cancellation, retained outcomes and duplicate suppression
- [x] Document that local transport success is not remote executor, conversation or vision-routing acceptance

## Phase 6 — Shared package delivery and upgrade safety

Objective: deliver an independent shared package without any execution-location branch dependency. Files: macOS/Windows manifests and release workflows, component release definitions, consumer dependency metadata, signing/onboarding documentation. Tests: approved clean-machine install, repair, upgrade, compatibility and uninstall on both required platforms.

- [ ] Build the shared package with pinned helper and notices using existing dependency conventions
- [ ] Declare CLI and desktop integration dependency metadata without building the full Avalonia app
- [ ] Implement compatible discovery and explicit development overrides without disturbing active sessions
- [ ] Verify upgrades do not replace an incompatible active broker or replay work
- [ ] Verify removing one consumer retains dependencies needed by another
- [ ] Verify permission attribution, onboarding, revocation and upgrades under shipped launch paths
- [ ] Document stable protocol compatibility separately from component package versions

## Phase 7 — Independent-component acceptance milestone

Objective: prove and report the useful local component milestone even if execution-location work is unavailable. Files: component/local-client tests, platform fixtures, this effort's verification notes and local integration documentation. Tests: targeted builds/unit/process tests, authorized macOS/Windows desktop trials and shipped-package lifecycle checks. No remote acceptance claims.

- [ ] Run reproducible generation and Go/C# build gates
- [ ] Run broker/backend/local-client tests including authentication, isolation, faults and recovery
- [ ] On both required platforms, verify accessibility actions, genuine pixel input, keyboard/dialog workflow and independent application-state/artifact readback
- [ ] Verify foreground indication, stop semantics, permission denial/revocation, target validation and documented human-focus limitations
- [ ] Verify local screenshot transport, CLI/.NET coexistence and shared-package install/upgrade/uninstall
- [ ] Verify Linux execution fails explicitly without machine fallback
- [ ] Conduct independent component security and implementation review and resolve findings
- [ ] Record exact commands, platform evidence, branch/SHA, retained artifacts and limitations
- [ ] Mark the local milestone separately from full-effort completion; list deferred conversation-routing gates explicitly

## Phase 8 — Execution-location prerequisites and integration

Objective: connect conversation-driven computer use through the existing execution-location model only after, or in parallel with, independent component delivery. This phase depends on the necessary execution-location interfaces; Phases 1–7 do not. Files: existing execution effort; source/proto/agent.proto where required; source/server/internal/conversation, internal/hostsvc, internal/worker and pkg/agentclient; executor adapters, source/clients/cli and screenshot/vision adapters. Tests: targeted executor security/routing tests and cross-interface integration using distinct host/client environments.

- [ ] Verify current execution-location branch HEAD, worktree state and implemented interfaces; preserve unrelated work and evidence
- [ ] Establish a routing integration worktree based on that verified foundation and incorporate the independent component through reviewed integration
- [ ] Map only required execution-location tasks to this integration; record unrelated workspace tasks separately rather than blocking local delivery
- [ ] Complete or verify required executor authentication, pairing/revocation, local consent and security review using the existing contract
- [ ] Complete or verify explicit bindings, capability registration, executor/process identity and stale-ownership rejection
- [ ] Map remote execution IDs and acknowledgements to broker-local operation records; verify reconciliation and no replay across both boundaries
- [ ] Register broker capabilities on the selected executor and validate trusted conversation/executor/session bindings end to end
- [ ] Preserve execution location and approval ownership through delegated/nested work; reject unsupported entry points
- [ ] Carry screenshots/capture metadata through executor transport with payload limits, protected logs and explicit vision destination
- [ ] Verify unavailable executors, denied/revoked permissions, disconnect, cancellation and reconnect without host fallback or duplicate input
- [ ] Document prerequisites actually completed versus independently delivered by the execution-location effort; do not assume planned code works

## Phase 9 — Integrated acceptance and full-effort handoff

Objective: establish full conversation-driven acceptance, distinct from the earlier local milestone. Files: cross-component integration tests, platform acceptance fixtures, verification notes and CLI/agent/installation documentation. Tests: authenticated routing and fault injection, both required platforms, selected-machine screenshot/vision round trips and delegation; broader suites only where shared-interface impact warrants them.

- [ ] Verify explicit host-versus-client targeting with different machines or isolated controlled endpoints and prove no silent fallback
- [ ] Verify real authentication, stale ownership rejection, cross-conversation isolation, delegated propagation and direct/external entry-point enforcement
- [ ] Verify cancellation/disconnection and lost-response reconciliation across host, executor and broker without duplicate side effects
- [ ] Verify screenshot and configured vision-processing destination end to end through the selected executor
- [ ] Repeat affected macOS/Windows desktop and packaging gates through the integrated path; do not substitute mocked or historical local tests
- [ ] Conduct independent integrated security and implementation review; resolve findings or report concrete blockers
- [ ] Document supported boundaries, Linux follow-up, compatibility lifecycle, privacy and troubleshooting
- [ ] Record final branch/SHA, exact verification commands, platform evidence, limitations and retained artifacts
- [ ] Request full-effort completion review only when both milestones pass; no push or landing of either effort without separate authorization
