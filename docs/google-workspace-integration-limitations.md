# Google Workspace OAuth foundation — integration limitations

The Google OAuth library now has Google-only coordinated storage, validated
identity, explicit disabled-by-default configuration, and retained agent lifecycle
wiring. It is not yet a usable Workspace tool integration: client/RPC surfaces and
production upstream binding remain pending; HTTP transport is a separate slice.
No Google account was accessed, app registered, or live sign-in performed.

## Ownership and contract

Cercano owns the Google Desktop OAuth registration, browser consent, refresh,
credential storage through `secrets.Store`, local status, and disconnect/revoke.
The community `google_workspace_mcp` is intended to provide tools only. It must
never receive refresh tokens or persisted credentials. Future integration must
supply only short-lived access tokens, not place tokens in MCP environment
variables, command arguments, config files, or logs.

`NewManager` requires an explicit registered client ID and a nonempty, unique
supported-feature scope set. There are no default Google scopes or fabricated
client credentials. Register a Google Desktop OAuth client and configure its
metadata at the future host boundary. A desktop client secret, if required by
Google, is public application metadata, not a confidential client credential.
Use one Manager per connection. Keys are namespaced `google-workspace:<connection>`;
connection identifiers must be stable and application-controlled, not account
identity claims. Grants obtain immutable subject and verified email from Google's
fixed authenticated HTTPS UserInfo endpoint before publication; refresh rejects
subject mismatch. Legacy payloads without identity require reauthentication.
Status describes the stored validated identity and local grant state, not
continuing remote authorization. Identity scopes are explicit, not auto-added.

The browser flow binds IPv4 loopback on an ephemeral port, uses random state and
S256 PKCE, requests offline access and consent for the entire configured scope
set upfront, and validates callback host, method, path, origin, state cardinality,
and code/error exclusivity. Invalid callbacks do not consume the attempt; valid
callbacks are one-shot. The five-minute flow/context closes the listener. Token
HTTP is HTTPS to fixed Google endpoints, bounded in time and response size, and
never follows redirects. Provider bodies and transport errors are not exposed.

Refresh is serialized, starts 30 seconds before expiry, preserves an omitted
refresh token, and persists rotations before returning an access token. Initial
consent must return a refresh token and explicit sufficient granted scopes;
refresh responses may omit scopes and then inherit the stored grant (OAuth token
response semantics), but an explicit reduced scope response fails closed.
Configured required scopes are checked on every credential load. There is no
external-token import or Google token introspection in this unit.

For coordinated credentials, disconnect commits revision-fenced local logout
before attempting remote revocation using the refresh token (access token
fallback). Already-logged-out records advance the tombstone revision without
revocation, fencing pending login while preserving user-visible idempotence.
Legacy isolated CRUD managers retain revoke-then-delete behavior. Failure to
confirm remote revocation is surfaced separately from local mutation failure. Rejected/unpersistable newly issued
browser grants receive best-effort revocation. No auxiliary token retry file is
created. A lost response or malformed provider response can prevent cleanup;
Google account settings remain the recovery path. `invalid_grant` requires new
sign-in; it does not silently delete local credentials or infer account identity.

## Limitations ledger

| Item | Owner | Evidence / present boundary | Workaround and cost | Disposition |
|---|---|---|---|---|
| HTTP MCP integration | Cercano integration maintainer | This package has no MCP dependency or caller. `Token` returns access only; no transport sends it. | No Workspace tools usable yet. Implement authenticated HTTP MCP lifecycle, request-time token delivery and expiry handling without token env/config persistence. | Pending separate unit. |
| Supported-scope configuration | Cercano feature owner | `Config.Scopes` is mandatory, explicit and testable; partial/empty grants and expanded required scopes fail closed. The complete Workspace feature/scope inventory is not settled here. | Define a reviewed supported-feature matrix and pass its full scope union upfront. Cannot enable production login until configured. No administrator privileges are implicitly selected. | Pending configuration; ownership/upfront-consent decisions remain settled. |
| External-token scope validation, expiry, persistence | Cercano + upstream MCP maintainer | This library validates Google-issued response scopes and expiry for its own grant only. It has no import API. Upstream external-token acceptance, scope checks, expiry behavior, and caches have NOT been verified in this unit. | Audit pinned upstream source and test partial/expired tokens and absence of disk persistence before integration. Do not assume an access token proves scope coverage or disables upstream caching. | Blocking MCP integration, not implemented. |
| Upstream no-refresh-token boundary | Cercano + upstream MCP maintainer | Manager never exports refresh tokens; no upstream code runs in this unit. Tool-only external-token mode is a requirement, not verified upstream behavior. The [Phase 1 record](google-workspace-phase1-audit.md) specifies the required strict-mode patch contract, not an implemented upstream diff. | Pin/audit or adapt upstream so OAuth initiation, refresh, ambient-credential fallback and credential persistence are disabled throughout dispatch/caches; test request-time identity/scope/expiry binding and disconnect/shutdown cleanup. A maintained patch may require rebases and repeated security regression review; exact cost remains unknown. | Blocking MCP integration; pinned source evidence recovered in Phase 1 record, strict-mode patch and runtime acceptance still outstanding. |
| Google registration / verification | Cercano app owner | Client ID is required; no registered credentials supplied, no verification claim made. Scope sensitivity/verification depends on the final supported scope inventory. | Register Desktop app, configure consent branding/test users, assess sensitive/restricted scope verification and any required security assessment. Testing-mode refresh-token lifetime and organization policy may limit use. | Pending external setup and Google approval as applicable. |
| Remote-host callback topology | Cercano host/UI maintainer | Listener is on the server process's `127.0.0.1`; opener is injected. No manual/OOB or remote relay fallback. | Supported topology is browser and Manager on the same desktop only. Remote/container hosts need a separately reviewed local broker/forwarding topology; do not expose callback on all interfaces. | Explicitly unsupported in this unit. |
| Shared credential coordination | Cercano host maintainer | Google-only native-secret adapter and revision-fenced manager paths are implemented: locked bootstrap, conditional login publication, refresh snapshots, request admission, and revision-aware disconnect. Missing coordinated records retain a tombstone revision so disconnect fences pending first login. Legacy/unrecognized records are rejected, not migrated. | Production wiring must route every Google participant through this authority and exclude legacy writers. No other provider is migrated. Native keychain acceptance and host wiring remain pending. | Offline library implementation; not an integrated product claim. |
| Private lock authority / platform support | Cercano credential maintainer | Google opts into descriptor-relative no-follow traversal, owner/ancestor/ACL checks, and root-identity validation. Lock files must be private, regular, single-link, and current-user-owned. Darwin tests cover unsafe ancestors, replacement, and ACL rejection. | Symlinked or ACL-bearing authority paths fail closed. Linux is cross-compiled, not runtime-tested. Windows and other unsupported platforms reject Google coordination until audited native equivalents exist. Local filesystem/flock semantics and trusted root/current UID are assumptions. | Explicit platform limitation; other providers' locking behavior unchanged. |
| Refresh rotation persistence failure | Cercano credential owner | Refresh rotations are persisted before returning access tokens; a failed save returns `ErrCredential` without releasing the new access token. Google may already have invalidated the previously stored refresh token. | Repair credential storage and retry; if Google rejects the old refresh token, reauthentication is required. No atomic transaction spans Google rotation and local persistence. | Explicit recovery limitation. |
| Runtime verification | Cercano release/test owner | Offline mock transport, memory-secret, guard, callback-handler and local-loopback tests pass. No real keychain, browser launch, Google HTTP, Workspace API, or MCP runtime was exercised. | Authorized manual desktop acceptance and platform keychain coverage remain necessary; do not interpret Go test success as full integration success. | Outstanding. |

## Integration baseline and production coordination gate

The approved integration planning documents were carried into this feature branch
as `56f3288cf502d3fc66898e3b5d7c5aba96416f48`, preserving the foundation commits.
A subsequent offline baseline reran the two package test suites, the focused
`TestDisconnectAbsentKeychain` regression, and both package race suites with
`GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`; all passed. No integrated or live
acceptance is implied.

Source inspection found a prerequisite beyond connecting existing interfaces:
`source/server/internal/hostsvc/credentials/coordinated.go` explicitly supplies no
native record adapter, initial-record creation/adoption, or production lock-root
selection. Its exclusion root must be private, stable across generations, and
shared by all participants in the credential authority. Raw legacy records are
rejected rather than adopted. These are security and persistence semantics, not
mere transport plumbing. Production Google wiring must not simply remove the
manager's coordinated-store rejection or wrap the legacy store without defining
bootstrap and exclusion authority. The user has now approved the Google-only
production coordination prerequisite. This approval permits that narrowly scoped
implementation; it does not establish implementation or test completion, authorize
implicit migration of existing provider credentials, or approve broader credential
architecture changes. The parent recovered the completed upstream source audit:
revision `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`, declared MIT license,
Python >=3.11 and FastMCP >=4.1.2. Unmodified external-token mode does not meet
the actual-grant/expiry and strict ownership contract. See the
[Phase 1 audit record](google-workspace-phase1-audit.md) for pinned source evidence,
required patches, the explicitly UNAPPROVED candidate feature/tool/scope inventory,
and runtime prerequisites. No upstream runtime contract tests have run; source
review is not compatibility acceptance. The supported integration must stay
disabled until the strict contract is implemented and tested.

## Token-only HTTP transport slice (2026-11-28)

MCP host supports explicit nonsecret HTTP endpoint/credential references and an
injected per-request credential resolver. Existing stdio configuration and tool
permission behavior remain intact. The HTTP transport restricts credentials to
the configured endpoint, rejects redirects and unsafe URLs, uses HTTPS remotely,
and permits only the narrow literal-loopback HTTP case. Missing resolver fails
closed. SDK stream retries are disabled; failed tool calls are not replayed.

Local fake-server tests exercise actual SDK initialization, discovery and calls,
credential rotation/admission, config persistence, cancellation/shutdown,
401/404/connection failures and single mutation attempts. Independent review
reproduced two echo leaks (previous bearer after rotation and JSON-escaped bearer
in multiline SSE); permanent regressions fail before fixes. Bounded in-memory
session history and complete-event JSON sanitization close those cases. Resource
limits fail closed. This is protection against accidental/raw/JSON token echoes
from a trusted endpoint, not prevention of arbitrary malicious encoding by a
server that has already received a bearer token.

Independent re-review found no blocker; full MCP-host race tests, focused normal
tests, vet and whitespace checks passed. Parent reran the full MCP-host race suite
with offline Go settings successfully. Production Google resolver/session wiring
and real upstream remain disabled pending strict upstream contract acceptance;
this transport slice alone does not expose Workspace tools.

The available `python3` 3.14.6 environment was probed without installs on
2026-11-28: fastmcp, google.auth, googleapiclient and httpx were all absent.
Upstream runtime contract execution is blocked in this environment. Pinned source
review and mock-server integration are not substitutes for that execution.

## Identity and retained agent lifecycle (2026-11-28)

`config.GoogleWorkspace` is disabled by default. Registered Desktop client
metadata, stable connection, same-desktop topology and approved explicit scopes
(including identity scopes) are required. No defaults silently enable sign-in.
Setup validation runs before opening secrets, browser or Google HTTP. Startup
composition retains one lifecycle using `OpenGoogleStore`; fence cancels work,
and shutdown drains it without revoking the account. Configuration is frozen
until restart. Internal lifecycle/status APIs contain no credentials; RPC/UI and
upstream wiring remain later gates.

Independent review found one opener deadline propagation defect, reproduced by
an offline probe and fixed with a context-aware login entry while preserving the
legacy callback API. Permanent tests cover attempt timeout, caller cancellation,
shutdown, callback cleanup and manager release. The old coordination fixture
lacked validated identity; its timeout was reproduced, its fake UserInfo/payload
updated without weakening production checks, and bounded waits added.

Parent verification passed normal Google/credentials/config suites and targeted
race tests across googleworkspace, hostsvc/credentials, config, server and command
composition (`TestIdentity|TestLegacyIdentity|TestLifecycle|TestGoogle|
TestProductionComposition|Test.*Shutdown|Test.*Fence`). Implementer/reviewer vet
and targeted integration checks passed. All used offline Go settings and mock
Google/native-store dependencies. These are not live keychain/browser acceptance.

## Coordinated credential slice verification (2026-11-28)

Parent verification from `source/server`, with `GOPROXY=off GOSUMDB=off
GOTOOLCHAIN=local`, passed for `./internal/googleworkspace ./internal/secrets
./internal/hostsvc/credentials ./internal/filelock`: `go test ... -count=1`,
`go test -race ... -count=1`, and `go vet ...`.

Independent review reproduced two initial defects: logged-out disconnect did not
fence pending first login, and unsafe ancestor permissions allowed lock-root
replacement. Permanent regression tests failed before fixes. The fixes advance
logout tombstones conditionally and use a Google-only private lock authority.
A second independent review found no checkpoint blocker under the documented
root/current-user trust boundary; its tests, race tests, vet, targeted Darwin
probes, Linux/Windows test cross-compilation/vet and diff whitespace checks passed.
Cross-compilation is not runtime acceptance. No accounts/native keychain were used.

Host wiring, validated Google identity, HTTP MCP, user surfaces and upstream
runtime tests remain outstanding. Windows Google coordination intentionally fails
closed. Earlier foundation verification below is historical, not integrated
acceptance evidence.

## Recorded verification

Commands run from the feature worktree's `source/server` with `GOPROXY=off` and
`GOTOOLCHAIN=local` (no dependency/toolchain installs):

- `go test ./internal/googleworkspace ./internal/secrets -count=1`: PASS.
- `go test -race ./internal/googleworkspace ./internal/secrets -count=1`: PASS.
- `go vet ./internal/googleworkspace`: PASS.

Tests cover configured scope requirements, fresh/missing/expired tokens,
serialized refresh and rotation persistence, omitted refresh token, changed
required scopes, malformed/provider/network errors with redaction, invalid grant,
read-only/disabled policy, storage failures, disconnect revocation and deletion
failure, callback state/host/origin/method/duplicate/replay rejection, PKCE exchange,
consent denial, cancellation/opener failure, missing refresh/scopes, cleanup after
save failure, redirect rejection, and coordinated-store fail-closed behavior.
Token/revoke HTTP uses a mock RoundTripper only. Browser-flow tests make HTTP
requests exclusively to their ephemeral local loopback callback, not Google.
No full server/CLI suite or end-to-end acceptance is claimed.
