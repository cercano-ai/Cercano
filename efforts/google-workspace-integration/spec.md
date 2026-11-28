# Cercano-owned Google Workspace integration

## Problem and motivation

Cercano needs a first-class Google Workspace connection: users authorize Cercano through Google's browser consent flow, and Cercano manages the resulting account connection. The community google_workspace_mcp server supplies Workspace tools, not account ownership. Requiring users to configure a separate login, maintain token files, or register their own Google application would not provide the agreed experience.

A tested OAuth library foundation exists on branch `feat/google-workspace-oauth-foundation` in `.google-workspace-oauth`, with foundation commit `00be090b780f` and disconnect correction `6f125d1cb48d`. It is not wired into the running product. This effort completes the host, transport, and user-facing integration to the extent possible without external credentials, while identifying explicit gates for live acceptance and release.

## Goals

Cercano owns browser authorization, consent, credential storage, token refresh, account connection status, reconnect, local disconnect, and attempted Google revocation. Users grant Cercano access through a Cercano-owned Google OAuth registration. The community server receives short-lived access tokens only; it must not receive refresh credentials, initiate an independent sign-in flow, or persist user credentials.

The running agent integrates this lifecycle with its existing secrets coordination and request-admission boundaries. Concurrent requests, reconnect, disconnect, refresh, and shutdown must not resurrect stale credentials or publish obsolete refresh results. Credentials remain protected by Cercano's existing cross-platform secrets API.

Authenticated HTTP Model Context Protocol (MCP) connectivity supplies access tokens at request time, uses the existing MCP host lifecycle and tool permission boundary, and preserves existing subprocess integrations. The Google connection can expose the approved supported Workspace tool set through the community server.

Users can connect Google, see meaningful connection status and account identity, reconnect, and disconnect through Cercano's existing client/server interaction patterns. Errors distinguish missing application setup, declined permissions, expired or revoked authorization, unavailable secret storage, and upstream connection failures without exposing credentials.

The integration requests the permissions needed for the approved supported features upfront. It validates actual grants and does not silently treat a requested permission as granted. The feature-to-tool-to-scope inventory is explicit and reviewable before live sign-in is enabled.

## Non-goals

This effort does not build a replacement Workspace tool suite, delegate authentication to upstream, or make the official Google Workspace CLI the primary integration. It does not introduce service-account impersonation, administrator privileges, domain-wide delegation, or a requirement that end users create Google Cloud projects.

Offline completion does not establish Google verification, production release readiness, or successful live Google integration. A hosted authentication backend, remote browser callback relay, and remote/container sign-in support are not implied by the existing desktop loopback foundation; any expansion requiring a new topology decision needs approval.

## Existing implementation and relevant boundaries

`source/server/internal/googleworkspace/auth.go` and `login.go` implement configurable client metadata and scopes, secrets-backed credentials, browser authorization with loopback callback, state and Proof Key for Code Exchange (PKCE), token refresh, grant/expiry checks, and disconnect/revocation. `auth_test.go` contains offline tests. Prior task results report targeted tests, race tests, and package vet passing; execution must reverify the integrated changes.

The current Google manager rejects coordinated stores rather than bypassing revision fencing. `source/server/internal/secrets/coordination.go` defines `Coordinated`, `SnapshotRefresher`, and `RequestCredentials`; completing this boundary is required before production host wiring.

`source/server/internal/mcp_host/config.go` currently describes subprocess command, arguments, and environment. `manager.go` owns hosted connection lifecycle and offers a transport factory seam. Neither configured environment values nor command arguments are appropriate credential delivery channels. Existing subprocess configurations must continue working.

The worktree's `docs/google-workspace-integration-limitations.md` records implementation gaps, upstream audit requirements, topology limits, and verification gaps. Maintain it as an evidence-backed ledger, not a list of assumed compatibility claims.

## Approved decisions

Cercano exclusively owns authentication and refresh. The user explicitly selected this over delegating authentication to the community server. This preserves account lifecycle control and keeps long-lived credentials out of the tool server. That decision is settled and is not reopened by this effort.

Use the existing cross-platform secrets API, including its coordination facilities where applicable. Do not add a separate plaintext token store or weaken existing publication and mutation policies.

Start with the community Workspace MCP server for Workspace functionality and supply short-lived tokens through its external-token integration. The agreed implementation sequence is coordinated host credentials, authenticated HTTP MCP integration, Connect Google surfaces, and offline then authorized live acceptance. Upstream compatibility must be demonstrated against a pinned revision; documentation alone is insufficient.

Request permissions upfront for supported features, not incrementally as tools are invoked. The exact supported feature inventory and resulting scopes remain an explicit review gate, not authorization to request every available upstream scope.

Track upstream limitations and workarounds, with evidence, ownership, security/maintenance/usability costs, and disposition: configuration, Cercano change, upstream contribution, or an explicit reconsideration requiring approval. Do not prefer an offering merely because it is official.

These choices were approved in conversation. This document records them without manufacturing alternative architectures or treating unresolved external prerequisites as settled facts.

## Security and compatibility requirements

Refresh tokens and any confidential credentials stay inside Cercano's secrets boundary. Tokens must not appear in persisted MCP configuration, command arguments, ordinary configured environment values, status payloads, logs, or error messages. Runtime transport credentials must be restricted to the intended endpoint and must not leak through redirects or unrelated requests. Remote transport requires appropriate authenticated encryption; local transport exceptions must be narrowly justified and tested.

Account identity must come from validated authorization data, not caller-supplied email. Bind the Cercano connection to the authorized Google identity and upstream session. Missing grants, identity mismatch, invalid expiry, and rejected tokens must fail safely. Confirm upstream behavior for actual scopes, expiry, caching, account binding, and credential persistence rather than assuming external-token mode enforces them.

Credential refresh publication must respect revisions and cancellation. Disconnect must prevent future credential admission and stale refresh publication. Report remote revocation failure separately from local removal; do not claim revocation succeeded when it did not. Document that previously issued access tokens may remain valid remotely and that refresh rotation followed by storage failure may require reauthentication.

Preserve existing tool confirmation, permission mode, and allowlist behavior. Google consent does not replace tool-action authorization. Avoid automatic replay of side-effecting Workspace operations merely because authentication changed.

Client/server interfaces must remain compatible according to repository conventions. Test interface changes across their actual integration boundaries rather than relying only on library tests.

## Acceptance criteria

Offline acceptance requires executable tests demonstrating browser state/PKCE handling, callback cancellation and cleanup, granted-scope validation, expiry handling, coordinated refresh, persistence failure, stale publication rejection, reconnect/disconnect races, revocation failure reporting, and secret redaction.

HTTP MCP integration tests must demonstrate runtime token delivery to the intended target, connection startup/shutdown and cancellation, authentication failures, refresh behavior, absence of credential persistence, and preservation of existing subprocess MCP behavior and tool permissions. Tests must cover credential and connection changes without unsafe replay of mutations.

Client/server tests must demonstrate Connect Google setup/error states, connection status, reconnect/disconnect behavior, and credential-free response payloads. Do not advertise a working connection when app metadata or approved scope configuration is absent. Unsupported callback topology must produce a clear limitation rather than silently opening a browser on the wrong machine.

A pinned upstream audit and reproducible tests must establish the short-lived-token-only contract before enabling that integration. If upstream cannot meet it, record the failing behavior and necessary change; do not relax the contract to finish.

Live acceptance is a separate gate requiring a registered Cercano Google desktop client, reviewed feature/scope inventory, appropriate consent/test-user setup, and explicit account-access authorization. It must verify real sign-in, representative supported tools, declined permissions, token expiry/revocation, restart, and disconnect. Google sensitive/restricted scope verification and applicable security assessment are release prerequisites evaluated against the complete data flow, including cloud inference where relevant.

## Execution boundaries and completion reporting

Continue from the existing isolated feature worktree and preserve unrelated changes. The planning documents are authored in the primary repository; execution must carry the approved documentation commit into the feature worktree without discarding its existing commits. Checkpoint completed units, obtain independent review, and fix concrete findings with reproductions and regression tests. Do not push or land on main without authorization.

Safe autonomous work includes repository implementation, mock-backed tests, read-only upstream research, and documentation. Do not fabricate registration metadata, access Google accounts, incur paid services, or perform system-wide installations. Missing credentials should block live acceptance, not unrelated offline engineering. Stop for consequential unresolved design choices or required external permissions; do not silently weaken boundaries.

The completion report must separate implemented and tested behavior, source-reviewed upstream claims, untested live behavior, remaining blockers, and release prerequisites. Include exact branch/commit/worktree state, test outcomes, and a maintained limitations ledger. No claim of complete Workspace integration is warranted while required live acceptance or upstream contract checks remain outstanding.
