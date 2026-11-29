# Google Workspace Integration

Implement the approved spec.md without reopening Cercano's exclusive OAuth ownership or upfront supported-feature permission decisions. Continue implementation in `.google-workspace-oauth` on `feat/google-workspace-oauth-foundation`; preserve unrelated work. Do not push or land. Offline completion and live/release acceptance are distinct milestones. Do not fabricate Google registration metadata, access accounts, or install system-wide dependencies. Stop for consequential unresolved design choices rather than weaken the approved boundary.

## Current execution boundary (2026-11-28)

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

## Phase 6 — Authorized live acceptance and release gates

Objective: identify and, only with separate authorization and prerequisites, verify real Google behavior. Files: approved configuration inputs, supported-feature/scope documentation, acceptance records, and limitations ledger. Tests: designated Google test account, real keychain/browser acceptance on supported platforms, and representative Workspace calls. These tasks are not permission to access accounts or release.

- [-] Obtain human approval of the complete supported-feature and upfront-scope inventory before enabling live sign-in.
- [ ] Obtain genuine Cercano-owned desktop OAuth registration metadata and consent/test-user setup through approved configuration channels.
- [-] Assess Google verification, restricted-scope obligations, and any security assessment against actual deployment and data flow; document release blockers.
- [ ] Obtain explicit authorization for the designated test account, installation/runtime prerequisites, and live test scope; remain blocked until granted.
- [ ] Verify real browser consent, declined permissions, keychain persistence, representative supported tools, token expiry/revocation, restart, reconnect, and disconnect on supported platforms.
- [ ] Record platform and upstream limitations and separate live-tested behavior from mock-tested behavior.
- [ ] Produce a final readiness report; do not push, land, release, or claim production readiness without the required separate approvals.
