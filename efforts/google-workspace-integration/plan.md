# Google Workspace Integration

Implement the approved spec.md without reopening Cercano's exclusive OAuth ownership or upfront supported-feature permission decisions. Continue implementation in `.google-workspace-oauth` on `feat/google-workspace-oauth-foundation`; preserve unrelated work. Do not push or land. Offline completion and live/release acceptance are distinct milestones. Do not fabricate Google registration metadata, access accounts, or install system-wide dependencies. Stop for consequential unresolved design choices rather than weaken the approved boundary.

## Current execution boundary (2026-11-28)

Phase 2 is implemented and offline-tested. Phase 3 generic HTTP transport is
implemented and reviewed, but production Google resolver/session invalidation
binding remains blocked on the pinned upstream strict-token-only adaptation and
runtime contract acceptance. User-authorized project-local CPython 3.13.9 / uv
0.9.13 now use the frozen upstream lock: seven imports and 27 upstream baseline
tests pass, while 14 strict desired-safe contract probes yield 11 failures and 3
passes. The earlier missing-dependency/no-execution state is superseded. Actual
unchanged pinned upstream code executed with mocked Google boundaries, not live
Google or integrated Cercano/upstream HTTP. Source-only readiness is established;
packaged installation failed offline due to missing build cache. Direct-helper
probes do not establish HTTP route reachability or general no-persistence.
No auth adaptation or production binding has been implemented. The authoritative
trusted grants/expiry/identity metadata source and connection-generation binding
remain unresolved security architecture requiring review; no new protocol,
validation channel or topology has been chosen. Bounded independent review of
the new harness/runtime evidence completed: sequential reruns reproduced 27
passed, 11 failed / 3 passed, guard exit 97 and passing imports, with no blocking
harness defect for sequential use. The failures overlap, not 11 independent
vulnerabilities; absent authoritative attestation does not prove live expired
Google tokens are accepted. JWT delegation is not JWT acceptance, and the audit
guard is not an OS/native sandbox. Installed dependency files/hashes were not
independently revalidated; shared pytest basetemp requires sequential-only runs.
See scratch/google-upstream-review.md. Completed review checkboxes below still
refer to their earlier slices, not full integration acceptance. Mock client/server and HTTP tests remain
separate acceptance slices, not a complete client-to-Google-to-Workspace claim.
The candidate scope inventory remains incomplete/unapproved; live/release gates
remain separate. Phase 4 account surfaces are implemented and independently
source-reviewed with non-blocking caveats; fresh targeted race tests and complete
agentclient/MCP package suites pass. Phase 5 completed checkboxes refer to these
implemented slices, not the blocked complete end-to-end acceptance flow.
See docs/google-workspace-offline-verification.md,
docs/google-workspace-integration-limitations.md and
docs/google-workspace-phase1-audit.md for exact evidence and remaining work.
The durable harness at verification/google-workspace-upstream/README.md records
pins/provisioning and reproducible repository-root commands:
`bash verification/google-workspace-upstream/run-offline.sh imports` (exit 0),
`tests` (exit 0; 27 passed), `contracts` (exit 1; 11 failed / 3 passed), and
`guard-check` (expected exit 97; one import-time DNS denial). The other three
modes report zero blocked events. Detailed ignored reports are
scratch/google-upstream-runtime.md and scratch/google-upstream-contract.md.
These executed failures keep acceptance blocked; task checkbox glyphs are unchanged.

## Phase 1 — Establish baseline and integration contracts

Objective: confirm the existing foundation and make the implementation seams and upstream contract reproducible. Files: existing googleworkspace package/tests, secrets coordination interfaces, MCP host implementation, and docs/google-workspace-integration-limitations.md. Tests: rerun targeted foundation and secrets tests offline; record exact commands and results. Read-only source inspection is not runtime verification.

- [x] Inspect repository instructions and delegate git inspection of the existing feature worktree; record branch, full SHA, and unrelated changes.
- [x] Carry the approved planning-document commit into the existing feature worktree without losing its foundation commits or modifying unrelated work; do not merge or land onto main.
- [x] Reverify foundation tests and the absent-keychain disconnect regression using available dependencies and offline settings.
- [x] Trace actual agent startup/shutdown, coordinated secrets, client/server account-management interfaces, and MCP lifecycle; record exact implementation paths before editing.
- [x] Identify and pin the community Workspace server revision and record license and dependency/runtime requirements.
- [x] Audit external-token handling through authentication, tool dispatch, caches, credential stores, session binding, scope/expiry validation, refresh paths, and shutdown.
  - [ ] Establish whether tokens or OAuth state are persisted and whether independent login/refresh can occur.
  - [x] Record reproducible evidence and any required upstream patches in the limitations ledger.
  - [ ] Stop for approval if meeting the contract requires a new architectural choice; do not substitute refresh-token delivery or plaintext storage.
- [~] Draft the supported-feature, tool, and scope inventory for human review, including Google sensitive/restricted classifications and rationale; keep unapproved scope configuration disabled.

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
- [-] Integrate connection startup, cancellation, restart, shutdown, and credential changes with the existing MCP manager.
- [x] Define and test authentication failure handling without automatically replaying side-effecting tool calls.
- [-] Connect the pinned upstream external-token mode only when its audited contract is satisfied; isolate any necessary upstream patch and document ownership and maintenance costs.
- [-] Test token expiry, identity/session mismatch, missing grants, revoked authorization, disconnect during requests, redaction, and absence of credential persistence.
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

- [-] Exercise connect, consent/callback, persisted credentials, tool discovery/call, refresh, restart, reconnect, and disconnect through actual integration boundaries with controlled fixtures.
- [x] Cover denied/partial grants, state and PKCE validation, callback cleanup, expired tokens, identity mismatch, storage failures, stale refresh, and remote revocation failure.
- [x] Demonstrate endpoint-bound token delivery and credential-free config, logs, errors, and status payloads.
- [-] Run pinned upstream contract tests where an approved local runtime is available; otherwise mark this acceptance gate blocked rather than substituting source review for execution.
- [x] Recheck standard subprocess MCP behavior and permission enforcement.
- [x] Run targeted tests, race tests, and static checks appropriate to changed packages; expand integration coverage when interfaces change.
- [x] Obtain independent security and correctness review; reproduce any failures before fixing them and add regression coverage.
- [x] Update every limitation with evidence, owner, workaround costs, disposition, and verification status.
- [x] Checkpoint solved units using explicit paths and report branch/full SHA, worktree state, commands/results, offline acceptance status, and remaining gates. Retain the feature worktree because landing is not authorized.

## Phase 6 — Authorized live acceptance and release gates

Objective: identify and, only with separate authorization and prerequisites, verify real Google behavior. Files: approved configuration inputs, supported-feature/scope documentation, acceptance records, and limitations ledger. Tests: designated Google test account, real keychain/browser acceptance on supported platforms, and representative Workspace calls. These tasks are not permission to access accounts or release.

- [ ] Obtain human approval of the complete supported-feature and upfront-scope inventory before enabling live sign-in.
- [ ] Obtain genuine Cercano-owned desktop OAuth registration metadata and consent/test-user setup through approved configuration channels.
- [ ] Assess Google verification, restricted-scope obligations, and any security assessment against actual deployment and data flow; document release blockers.
- [ ] Obtain explicit authorization for the designated test account, installation/runtime prerequisites, and live test scope; remain blocked until granted.
- [ ] Verify real browser consent, declined permissions, keychain persistence, representative supported tools, token expiry/revocation, restart, reconnect, and disconnect on supported platforms.
- [ ] Record platform and upstream limitations and separate live-tested behavior from mock-tested behavior.
- [ ] Produce a final readiness report; do not push, land, release, or claim production readiness without the required separate approvals.
