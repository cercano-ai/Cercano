# Google Workspace Integration

Implement the approved spec.md without reopening Cercano's exclusive OAuth ownership or upfront supported-feature permission decisions. Continue implementation in `.google-workspace-oauth` on `feat/google-workspace-oauth-foundation`; preserve unrelated work. Do not push or land. Offline completion and live/release acceptance are distinct milestones. Do not fabricate Google registration metadata, access accounts, or install system-wide dependencies. Stop for consequential unresolved design choices rather than weaken the approved boundary.

## Approved broad-product execution boundary (2026-11-29)

The revised spec is approved. Broad end-user read/write direction is settled; do not ask the user to select that direction again. Phases 1–5 below retain historical bounded sample milestones, not completion of the broad product. The older Phase 3 blocked upstream item is superseded for implementation sequencing by Phases 6–9: extend the reviewed strict resource-only adaptation, not unchanged upstream external-token startup. Live scope approval does not block mock-backed implementation. The representative inventory must become a complete disposition map; new tools remain unsupported until their strict paths and tests pass.

Execute Phases 6–9 autonomously in the existing feature worktree, checkpointing reviewed slices. Do not enable real account access, invent registration, install system-wide dependencies, push, land, or release. Stop for a consequential new design choice or required external permission. Reverify affected tests rather than recycling historical results. Shared prepared Python runtime operations must remain sequential. The unchanged upstream wheel and the strict adapter have separate packaging evidence. See the current checkpoint below for the tested adapter inventory; neither artifact has release approval.

## Current engineering checkpoint (2026-12-01)

50 of 80 checklist items are marked done, including nested items. This count is not a release-readiness estimate.

| Phase | Evidence and remaining work |
|---|---|
| 6–7: Coverage and implementation | The [support ledger](../../verification/google-workspace-policy/support-ledger.json) accounts for all 118 upstream tool IDs: 24 constrained offline implementations, 60 deferred across the seven target apps, 33 deferred in other services, and one excluded authentication tool. The newest accepted operation creates an individual task with a title only. Applying or removing a Gmail label on an individual message is under development and is not counted. |
| 8: Host acceptance | At `3fc8160dfcf7`, `TestGoogleExpandedCatalogLifecycle` discovers the exact 24-tool catalog. It invokes two tools: Tasks create and Calendar list. A refresh changes the credential revision and fences both old handles; explicit reconnect and startup restore the read, and disconnect fences the replacement handles. Independent source review corroborated retained normal and race passes. This sequential test does not establish all-tool dispatch, reduced-grant behavior, or interruption of an in-flight call. The broader lifecycle task stays open. |
| 9: Installed package | `installed21` remains the last independently reviewed installed fixture. The opt-in Darwin/arm64 `installed22` fixture adds Sheets range reading. Retained runs report package checks, shell discovery without dispatch, and separate direct calls with synthetic HTTPS. A fresh run did not pass its final workspace comparison. Reconcile the discrepancy and finish independent review before advancing the accepted count; do not infer installed coverage for Tasks listing or individual task creation. |
| 10: Live use and release | No live account access, production activation, push, landing, or release is authorized. The offline counts above are not a live support matrix. |

## Historical bounded execution boundary (2026-11-28)

The narrative below is retained historical evidence. Its statements requiring a fresh human choice of broad features, calling the inventory complete, or describing all packaging as absent are superseded by the approved scope and new phases. References to Phase 6 live gates below refer to what is now Phase 10.

The bounded strict resource-only `workspace_app` factory and Go Lifecycle-owned
private runtime/catalog now exist. Actual opted-in factory/owned-host and
Lifecycle/catalog integration passed offline, normally and under race, for ONE
Tasks `list_task_lists` ceiling (`tasks` v1, exactly `tasks.readonly`). The final
resource re-review closed its prior cold-bootstrap hold (historical 48 strict tests,
now superseded by the 53-pass bounded contract closure below); the
final Go re-review confirms the cancellation fix without a new bounded blocker.
This supersedes earlier claims of absent application composition, not the
historical unchanged-source 11-fail/3-pass results or broad readiness gates.

The selected authority is trusted host issuance metadata over an owned local HTTP
channel with an inherited prebound Unix listener, not tokeninfo, a broker or a
signing service. The unsuppressed cold probe observes exactly one permitted
urllib3 IPv6 `::1:0` local capability bind, not outbound traffic or a serving
listener. Current UID/root trust, non-sandbox instrumentation, home ACL rejection,
platform/native-keychain, packaging and live/release limits remain. There is no
default private runtime or policy approval. Scope inventory is complete as a draft,
not approved; genuine app metadata and separate live authorization remain gates.
The UI whitelists explicit upstream readiness; credentials alone do not imply it.

The earlier separate-slices-only/no-integrated-client-flow claim is superseded
by `scratch/google-client-acceptance.md` (latest closure). Actual client Connect
and synthetic OAuth callback/exchange into an isolated coordinated store now join
explicit strict runtime startup and permission-denied/allowed agent tool-loop
resource-journal evidence. Active refresh rotates distinct tokens and revision;
stale generation admission fails without replay and drains before explicit restart.
Restart is ONLY in-process lifecycle/store-wrapper reconstruction over a retained
memory backend/coordination root, not durable native/process restart. Reconnect/
disconnect invalidate cached handles. Deterministic before-tools/list-response
cancellation/drain, bounded ready-child exit/no-restart, client-only OAuth-stream
Close and bounded FIFO cleanup are also recorded. Exact final normal/race commands
and latest independent fresh-ready PASS results (14.145s/15.000s, superseding
historical 12.323s/14.537s) are in
`docs/google-workspace-offline-verification.md`; final independent re-review completed
PASS with bounded caveats (`scratch/google-client-acceptance-rereview.md`). Parent
reported offline `go vet ./internal/server` exit 0. Refresh cleanup is asynchronous;
explicit old-owner Close establishes drainage before restart. Not every Close has
a local timeout (the 90-second test timeout is the final process bound). Ready-exit
checks do not prove numeric exit status or long-duration no-respawn; historically
the disconnect handle was already stale after reconnect, a limitation superseded
by the independent fresh-ready regression below. Issuer fakes/artifact checks are not full
OAuth-input validation/provenance audits. Post-list atomic exclusion remains
unproven, not an established security bypass; bounded issuer-response/lock,
cancellation and post-unlock admission cases are now covered below, not exhaustive
interleavings. Native/bootstrap/keychain, durable process restart, platforms,
packaging, broad product/tool approval, live readiness and default activation gates
are unchanged. This bounded evidence does not complete full Phase 5 acceptance.

Recorded tests were not rerun for this docs-only reconciliation. Shared runtime
preparation/testing remains sequential-only; the earlier combined startup failure
has no proven root cause despite subsequent sequential race passes. Existing task
checkboxes below belong to the parent semantic workflow and are unchanged here;
their historical slice status does not imply integrated/live acceptance.

### Completed bounded contract/concurrency slices (2026-11-28)

`scratch/google-contract-closure.md` and its independent review record **53
maintained strict passes**, **4 preparation + 4 optimized preparation passes**,
zero covered audit/sentinel attempts, and standalone cold import/lifespan with
exactly one permitted urllib3 IPv6 `::1:0` capability bind and no forbidden events.
Independent reruns confirm this matrix. Cold `--tests` also passes 53, but disables
entry profiling and does not recheck its cold forbidden list after pytest: it is
not independent whole-warm-phase zero-attempt evidence. The maintained suite
separately accounts for covered hooks/sentinels, including caught exceptions.
The six real factory resource outcomes make one fake request each, without
refresh/replay; protocol/argument rejection makes none. Persistence, independent
login and refresh exclusion closes only for this trusted one-tool factory under
existing guards, not all upstream/native code, heap erasure or durable restart.
The parent marked the Phase 1 subtask done for that bounded factory; no checkbox
or spec is modified in this narrative-only update.

`scratch/google-concurrency-closure.md` and its independent static review record
real lock/busy exclusion while the issuer response is outstanding, cancellation
withholding with unchanged payload/revision, and a logout/reconnect barrier after
actual refresh unlock but before Manager admission. Stale publication/admission
cannot resurrect or overwrite the synthetic store-level reconnect; this is not
browser/Login reconnect or disconnect overtaking a held refresh lock. Captured
handles reject established generation/caller cancellation before Close while
registered, with no new admission/network dispatch. Caller-only cancellation now
asserts a live generation before and after rejection; no in-flight race proof is
claimed.

After those assertions were added, the parent independently ran offline from
`source/server` with `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`:
`go test -race ./internal/hostsvc/credentials ./internal/mcp_host -count=1 -timeout=90s`
(full-package PASS **19.714s / 7.297s**) and
`go vet ./internal/hostsvc/credentials ./internal/mcp_host` (exit **0**). The
independent Go review was a static pass only: its runtime attempt failed at the
guessed `/opt/homebrew/bin/go` path before tests launched. Parent execution
supplies runtime evidence; no successful reviewer runtime run is claimed.

The earlier ready-disconnect-pending checkpoint is superseded by
`scratch/google-ready-disconnect.md` and `scratch/google-ready-disconnect-review.md`:
independent normal **14.145s** / race **15.000s** PASS, with exact report commands
and environment recorded in `docs/google-workspace-offline-verification.md`.
A fresh ready generation's current handle succeeds through the strict tool loop
and active-revision admission before actual client `DisconnectGoogle` requires
local removal. Without owner Close, disconnected/nonready status, empty catalog
and generation-artifact drain follow within five seconds (`transport.lock` allowed).
The logged-out empty-payload tombstone has a changed revision; both former active
and tombstone revisions reject admission. Retrying the formerly working handle
errors with unchanged exact resource journal and no added issuer refresh. This is
bounded idle-ready eventual cleanup, not in-flight cancellation, independent
process-table proof or exhaustive publication interleavings.

The parent semantically marked Phase 3 lifecycle tests done for bounded one-tool
offline coverage. Phase 1 persistence/login/refresh contract closure is likewise
only for the trusted one-tool factory, not full inventory/product/live acceptance.
**Phase 3 broader upstream activation remains blocked; Phase 6 human scope approval
and assessment remain blocked.** The concrete next prerequisite is human selection
of supported features and exact upfront scopes, genuine registration and explicit
install/native/live authorization. Assessment additionally needs actual deployment/
provider dataflow evidence. Current runtime uses the existing source-only venv;
broader packaged release is not authorized or verified. Post-list atomic
registration exclusion remains unproven: canceled handles fail, but the generic
visibility gap is neither a new demonstrated security bypass nor solved. No
production/default change or wider support follows. Broader native/live/release
and lifecycle gates remain open; no checkbox/spec changes are made here.

## Phase 1 — Establish baseline and integration contracts

Objective: confirm the existing foundation and make the implementation seams and upstream contract reproducible. Files: existing googleworkspace package/tests, secrets coordination interfaces, MCP host implementation, and docs/google-workspace-integration-limitations.md. Tests: rerun targeted foundation and secrets tests offline; record exact commands and results. Read-only source inspection is not runtime verification.

- [x] Inspect repository instructions and delegate git inspection of the existing feature worktree; record branch, full SHA, and unrelated changes.
- [x] Carry the approved planning-document commit into the existing feature worktree without losing its foundation commits or modifying unrelated work; do not merge or land onto main.
- [x] Reverify foundation tests and the absent-keychain disconnect regression using available dependencies and offline settings.
- [x] Trace actual agent startup/shutdown, coordinated secrets, client/server account-management interfaces, and MCP lifecycle; record exact implementation paths before editing.
- [x] Identify and pin the community Workspace server revision and record license and dependency/runtime requirements.
- [x] Audit external-token handling through authentication, tool dispatch, caches, credential stores, session binding, scope/expiry validation, refresh paths, and shutdown.
  - [x] Establish whether tokens or OAuth state are persisted and whether independent login/refresh can occur.
  - [x] Record reproducible evidence and any required upstream patches in the limitations ledger.
  - [x] Stop for approval if meeting the contract requires a new architectural choice; do not substitute refresh-token delivery or plaintext storage.
- [x] Draft the supported-feature, tool, and scope inventory for human review, including Google sensitive/restricted classifications and rationale; keep unapproved scope configuration disabled.

## Phase 2 — Coordinated credentials and agent lifecycle

Objective: integrate the Google manager with existing revision-fenced secrets and agent lifecycle. Files: source/server/internal/googleworkspace/auth.go, login.go, auth_test.go, relevant secrets coordination adapters/tests, and agent lifecycle files identified in Phase 1. Tests: mock-backed grant/refresh/reconnect/disconnect concurrency and policy tests, plus targeted race tests. Preserve existing secrets consumers.

- [x] Define the connection lifecycle against existing coordination interfaces and request-admission rules; reuse established identity and configuration conventions.
- [x] Support coordinated credential loading, publication, and refresh without falling back to independent CRUD managers.
- [x] Fence refresh results against reconnect/disconnect and concurrent credential revisions; withhold credentials when persistence or admission fails.
- [x] Bind the authorized Google identity to the connection and reject account mismatches.
- [x] Wire manager creation, cancellation, and shutdown into the agent with explicit client metadata and scope configuration.
- [x] Keep missing registration and unapproved scope configuration as actionable setup-required states rather than enabling login with defaults.
- [x] Preserve local disconnect idempotence and separate local credential removal from remote revocation outcome.
- [x] Add regression tests for stale publication, simultaneous refresh, reconnect/disconnect races, mutation restrictions, storage failures, and rotation followed by failed persistence.
- [x] Run targeted Google Workspace and secrets tests and race tests offline; independently review the credential boundary and checkpoint explicit files.

## Phase 3 — Authenticated HTTP MCP lifecycle

Objective: add runtime short-lived-token delivery through the existing MCP host without changing subprocess behavior or tool authorization. Files: source/server/internal/mcp_host/config.go, manager.go, transport implementation/tests, and Google Workspace integration adapters. Tests: local fake HTTP MCP servers, config compatibility tests, token-isolation tests, and lifecycle integration tests.

- [x] Add non-secret transport configuration using repository compatibility conventions; keep existing command/args/env configurations working.
- [x] Supply credentials through a runtime resolver tied to request admission, never through persisted headers, ordinary environment configuration, command arguments, or logs.
- [x] Restrict credential delivery to the intended endpoint; reject unsafe redirects and enforce remote authenticated encryption.
- [x] Integrate connection startup, cancellation, restart, shutdown, and credential changes with the existing MCP manager.
- [x] Define and test authentication failure handling without automatically replaying side-effecting tool calls.
- [-] Connect the pinned upstream external-token mode only when its audited contract is satisfied; isolate any necessary upstream patch and document ownership and maintenance costs.
- [x] Test token expiry, identity/session mismatch, missing grants, revoked authorization, disconnect during requests, redaction, and absence of credential persistence.
- [x] Verify existing subprocess MCP integration, tool discovery, permissions, confirmations, and allowlists remain unchanged.
- [x] Run targeted transport and host integration tests offline; obtain independent review and checkpoint explicit files.

## Phase 4 — Connect Google user experience

Objective: expose Connect Google, status, reconnect, and disconnect through existing client/server patterns without leaking credentials or claiming unsupported topology. Files: server account-management handlers and protocol definitions identified in Phase 1, generated bindings where required, source/clients/cli integration surfaces, and associated tests/docs. Tests: client/server integration and UI state tests using fake browser and authorization services.

- [x] Add credential-free account lifecycle request/response contracts using the project's compatibility conventions.
- [x] Implement Connect Google, cancellation, account identity/status, reconnect, and disconnect surfaces.
- [x] Distinguish setup required, permission declined, insufficient grants, reauthentication required, secret storage unavailable, and upstream unavailable states.
- [x] Check callback topology before launching authorization; report unsupported remote/container sign-in clearly rather than opening a browser on the wrong host.
- [x] Preserve tool-action approval independently of Google consent.
- [x] Test client/server boundaries, cancellation and shutdown, partial failures, redaction, and truthful status after failed revocation or upstream connection failure.
- [x] Run targeted server/client integration tests and applicable UI tests; review and checkpoint explicit files.

## Phase 5 — Offline acceptance and limitation disposition

Objective: demonstrate the integrated lifecycle with controlled services and document precisely what remains unverified. Files: mock-service integration fixtures/tests in repository-standard locations, Google Workspace and MCP tests, user-facing setup documentation, and docs/google-workspace-integration-limitations.md. Tests: end-to-end client-to-agent-to-fake-Google-to-fake-MCP flow, targeted race tests, and appropriate static checks; no live Google traffic.

- [x] Exercise connect, consent/callback, persisted credentials, tool discovery/call, refresh, restart, reconnect, and disconnect through actual integration boundaries with controlled fixtures.
- [x] Cover denied/partial grants, state and PKCE validation, callback cleanup, expired tokens, identity mismatch, storage failures, stale refresh, and remote revocation failure.
- [x] Demonstrate endpoint-bound token delivery and credential-free config, logs, errors, and status payloads.
- [x] Run pinned upstream contract tests where an approved local runtime is available; otherwise mark this acceptance gate blocked rather than substituting source review for execution.
- [x] Recheck standard subprocess MCP behavior and permission enforcement.
- [x] Run targeted tests, race tests, and static checks appropriate to changed packages; expand integration coverage when interfaces change.
- [x] Obtain independent security and correctness review; reproduce any failures before fixing them and add regression coverage.
- [x] Update every limitation with evidence, owner, workaround costs, disposition, and verification status.
- [x] Checkpoint solved units using explicit paths and report branch/full SHA, worktree state, commands/results, offline acceptance status, and remaining gates. Retain the feature worktree because landing is not authorized.

## Phase 6 — Complete broad read/write coverage map

Objective: turn the representative inventory into an executable implementation specification for Gmail, Calendar, Drive, Docs, Sheets, Tasks, and Slides, with explicit dispositions for the wider upstream suite. Files: docs/google-workspace-scope-inventory.md, pinned upstream inspection records, strict policy and test inventory under source/server/integrations/google_workspace. Tests: static inventory/decorator/schema consistency and missing/unknown-policy rejection. This is engineering work, not live consent approval.

- [x] Read repository instructions and delegate feature-worktree Git inspection; record full SHA, branch, and unrelated changes before execution.
- [x] Enumerate pinned upstream tools and record implemented, candidate, deferred, or unsupported disposition; separate end-user operations from excluded administration/impersonation.
- [~] Map exact scopes, dynamic scope requirements, cross-service dependencies, methods, destinations, upload/download behavior, and send/share/delete/overwrite semantics for the seven target apps.
- [x] Verify scope classifications from primary sources where available; leave unknown classifications explicit and draft the concrete upfront consent union without enabling it.
- [~] Define per-service acceptance cases and a complete explicit policy ceiling; reject absent metadata rather than inherit upstream permissive defaults.
- [ ] Independently review mapping and drift checks; checkpoint the mapping and implementation checklist without claiming new runtime support.

## Phase 7 — Expand strict resource-only tool support

Objective: implement broad read/write functionality through actual pinned upstream tools while preserving the existing trust model. Files: strict adapter, workspace_app.py, upstream patches/preparation, policy definitions, resource fixtures and strict tests. Tests: per-tool schema/policy/grant checks and representative actual upstream reads/writes for each service. Delegate bounded per-service changes with disjoint ownership; serialize shared runtime preparation and acceptance.

- [x] Reverify the existing strict sample baseline and preparation checks before extending it.
- [~] Extend reusable request-bound service construction, explicit policy and tool registration without admitting login, refresh, storage, default-auth, impersonation, or global upstream startup.
- [~] Implement and test Tasks and Calendar end-user reads and writes.
- [~] Implement and test Drive, Docs, Sheets, and Slides reads and writes, including cross-service and media/export dependencies where supported; document unsupported operations precisely.
- [~] Implement and test Gmail reads, drafts, send, and message-management actions with fake resources only.
- [ ] Validate destination/method boundaries, schema injection rejection, missing grants, identity mismatch, expiry, 401/403, cancellation, redaction, and alternate-auth/store exclusion for each supported service.
- [ ] Test side-effecting failures and ambiguous completion without refresh-triggered or transport-triggered automatic replay; preserve ordinary MCP permission prompts and allowlists.
- [ ] Resolve any newly discovered architectural fork with human approval rather than relaxing endpoint or credential restrictions.
- [ ] Independently review and checkpoint each service slice; update support evidence only after its tests pass.

## Phase 8 — Broad offline application acceptance

Objective: join the expanded tools to real client, lifecycle, registry and agent permission boundaries. Files: source/server/internal/server/google_acceptance_test.go, googleworkspace integration tests, MCP catalog tests, verification/google-workspace-private fixtures, and CLI state tests when affected. Tests: controlled issuer/resources, representative reads and writes per service, lifecycle and negative cases.

- [~] Extend actual strict-factory integration to representative supported reads and writes across all seven target apps, without replacing the upstream tool implementation.
- [x] Demonstrate permission denial produces no resource action and approval permits the intended single action; test sends/shares/deletes/overwrites only against synthetic resources.
- [~] Exercise grant insufficiency, refresh/revision changes, reconnect/disconnect, child exit, startup cancellation and stale handles across the expanded catalog with no mutation replay.
- [ ] Recheck secret redaction, truthful account/tool readiness, subprocess MCP compatibility, and interface compatibility at affected boundaries.
- [ ] Run maintained strict/preparation/cold tests and opted-in integration sequentially, plus affected Go normal/race suites and vet; record exact commands and skips.
- [ ] Independently review security and correctness, reproduce defects before fixes, and checkpoint regressions.
- [ ] Reconcile evidence and residual scheduling/platform limitations without presenting bounded tests as universal persistence or race proofs.

## Phase 9 — Package and verify the strict runtime

Objective: deliver an isolated installable strict runtime and trusted startup path rather than relying on scratch source trees. Files: integration packaging/build scripts, release runtime manifest/bootstrap, preparation/provenance checks, and packaging verification docs/tests. Tests: clean isolated install, installed entry point/resources, explicit policy, private descriptors, startup/shutdown, and representative actual strict tool dispatch with fake resources. Reuse repository packaging conventions; escalate new trust/distribution architecture choices before implementation.

- [x] Inspect existing release/runtime packaging conventions and identify the bounded strict-adapter artifact layout and dependency provenance requirements.
- [~] Build and validate a pinned strict runtime artifact containing reviewed patches, adapter, policy resources, and entry point; keep unchanged-upstream wheel evidence separate.
- [ ] Install into an isolated environment and verify startup and resource loading without source-checkout or scratch-path dependence.
- [x] Wire trusted packaged runtime resolution and explicit supported policy into application composition while preserving setup-required/default-disabled live behavior.
- [~] Exercise installed private-host startup, discovery, representative reads/writes, cancellation, owner exit, and cleanup with synthetic credentials/resources only.
- [ ] Review artifact provenance, dependency/license/maintenance records, and platform behavior; report unavailable native/runtime checks as gaps, not cross-compile successes.
- [ ] Update setup, support inventory, limitations and release-readiness records; checkpoint reviewed offline deliverables and report remaining Phase 10 gates.

## Phase 10 — Authorized live acceptance and release gates

Objective: identify and, only with separate authorization and prerequisites, verify real Google behavior. Files: approved configuration inputs, supported-feature/scope documentation, acceptance records, and limitations ledger. Tests: designated Google test account, real keychain/browser acceptance on supported platforms, and representative Workspace calls. These tasks are not permission to access accounts or release.

- [-] Obtain human approval of the complete supported-feature and upfront-scope inventory before enabling live sign-in.
- [ ] Obtain genuine Cercano-owned desktop OAuth registration metadata and consent/test-user setup through approved configuration channels.
- [-] Assess Google verification, restricted-scope obligations, and any security assessment against actual deployment and data flow; document release blockers.
- [ ] Obtain explicit authorization for the designated test account, installation/runtime prerequisites, and live test scope; remain blocked until granted.
- [ ] Verify real browser consent, declined permissions, keychain persistence, representative supported tools, token expiry/revocation, restart, reconnect, and disconnect on supported platforms.
- [ ] Record platform and upstream limitations and separate live-tested behavior from mock-tested behavior.
- [ ] Produce a final readiness report; do not push, land, release, or claim production readiness without the required separate approvals.
