# Google Workspace broad read/write integration — approved scope

The user approved this revised scope on 2026-11-29. This main-worktree document repairs the approval tool's effort-path handoff. The detailed revised specification and historical evidence remain in `.google-workspace-oauth/efforts/google-workspace-integration/spec.md` and the feature worktree documentation. This specification supersedes the original unwired-foundation description.

## Goal

Complete first-class broad end-user read/write support across Gmail, Calendar, Drive, Docs, Sheets, Tasks, and Slides. Inventory the wider pinned upstream service suite explicitly rather than implying that a representative sample is a complete product. Users authorize Cercano, not an independently authenticating upstream server, and must not need their own Google app registration.

The existing implementation includes coordinated credential storage, identity validation, account RPC/UI, lifecycle ownership, private transport, strict resource-only factory, and bounded offline acceptance for `list_task_lists`. Those are implemented milestones, not broad-product acceptance. Historical test claims require re-verification when affected. Unchanged-upstream wheel packaging does not validate the strict adapter.

## Retained decisions

Retain the reviewed private-runtime architecture. Cercano alone owns OAuth, consent, identity, long-lived credentials, refresh, reconnect, and disconnect/revocation. Use the existing secrets and revision-coordination APIs. The pinned community implementation supplies actual tools using request-bound short-lived credentials only. It must not independently log in, refresh, persist credentials/OAuth state, or fall back to alternate authentication.

Fresh atomic admission must bind token, actual grants, expiry, identity and connection revision to the private runtime generation and exact request. Keep endpoint/method restrictions, lifecycle cancellation, stale-generation fencing, redaction and no automatic mutation replay. The private channel trusts current UID/root; it is not a same-user malware sandbox. Preserve ordinary MCP tool permissions; OAuth consent does not authorize tool actions.

Broad read/write direction is settled. Produce a complete tool-to-scope mapping and explicit supported policy, including dynamic scopes, service dependencies and write semantics. Do not inherit upstream all-tools/all-scopes defaults. Exact live scope approval remains pending but does not block safe mock-backed engineering. Consequential new architecture choices require approval rather than weakening restrictions.

## Deliverables

1. Complete pinned tool disposition and scope inventory, distinguishing supported/tested, candidate, deferred and unsupported operations; explicitly exclude unapproved administration, impersonation, domain-wide delegation and service-account actions.
2. Strict adapter and explicit resource-only tool registration for broad reads/writes across the seven target services, using actual upstream implementations.
3. Per-tool policy/schema/grant checks and representative actual upstream reads/writes per service through the client/lifecycle/registry/permission boundaries with fake issuer/resource endpoints.
4. An isolated installable strict-runtime artifact, verified entry point and resources, and trusted application composition without scratch-checkout dependency. Account connection and readiness remain distinct; live activation remains disabled pending external gates.
5. Updated setup, evidence, maintenance and provisional release-readiness documentation.

## Acceptance and constraints

Test denial before resource dispatch, success, insufficient grants, identity/service injection, expiry, 401/403, transport failure, ambiguous mutations without replay, cancellation, refresh/revision changes, reconnect/disconnect, child death, cleanup and secret redaction. Sends, shares, deletes and overwrites use synthetic resources only. Keep subprocess MCP compatibility. Independently review completed slices and reproduce bugs before fixes.

Run shared Python preparation/acceptance sequentially. Record commands, results and skips; Python instrumentation is not a native sandbox. Existing in-process retained-memory restart evidence is not native/durable restart. Do not claim post-list publication atomicity or exhaustive scheduling coverage without proof. Compile-only platform checks are not runtime acceptance.

Package and test the strict adapter separately from the unchanged upstream wheel. Assess provenance, dependency/license resources and installed execution without the source checkout. Missing native storage, home ACL, platform and durable restart checks remain explicit gaps.

## Authorization boundary

Continue safe offline implementation in the existing feature worktree, preserve unrelated changes, and checkpoint reviewed units. Do not fabricate registration, access real accounts, install system-wide dependencies, incur paid services, enable live tools, push, land or release without authorization. Missing live credentials must not block unrelated offline work.

Live acceptance requires genuine Cercano desktop OAuth registration, exact feature/scope approval, explicit safe account/resource authorization, native/platform verification, privacy and data-flow review including inference/storage, applicable Google verification/security assessment and Limited Use obligations, and separate release approval. Offline results cannot complete those gates. The one-tool milestone is not the completion condition for the next execution run.
