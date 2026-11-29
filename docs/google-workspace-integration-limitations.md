# Google Workspace OAuth foundation — integration limitations

Google-only native credential coordination, validated identity, explicit
disabled-by-default host configuration, and retained agent lifecycle wiring are
implemented and offline verified. Generic endpoint-bound HTTP MCP transport is
implemented and independently reviewed, but has no production Google resolver or
upstream session wiring. Credential-free account RPCs and the Connect Google UI
are implemented, mock-tested, and independently source-reviewed with no blocking
finding in the bounded review (see google-workspace-offline-verification.md).
Workspace tools remain
disabled: this is not full end-to-end integration. No Google account was accessed,
app registered, or live sign-in performed.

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
metadata through the implemented disabled-by-default host configuration. A desktop client secret, if required by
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
| Google HTTP/session integration | Cercano integration maintainer | Generic endpoint-bound HTTP MCP and injected per-request resolver are implemented/reviewed (`internal/mcp_host/http.go`; HTTP verification below). No production Google resolver/session wiring. | Bind actual identity, grants, expiry and coordinated revision to each request; invalidate sessions on disconnect/replacement and test integrated races. Already admitted remote work cannot be recalled. | Blocking Google enablement; transport alone is not Workspace readiness. |
| Identity, configuration and retained lifecycle | Cercano host/credential maintainer | Implemented/offline verified: fixed authenticated UserInfo, legacy reauthentication, disabled-by-default config, `OpenGoogleStore` startup composition, cancellation/fence/drain. See identity verification below. | Genuine metadata and approved scopes still required; configuration changes require restart. Native/browser acceptance remains separate. | Implemented slice; not live acceptance. |
| Account UI/RPC surfaces | Cercano UI/RPC maintainer | Implemented and mock-tested; bounded independent source review found no blocker. Google/Settings/Account race tests and full agentclient/MCP tests pass. See [verification](google-workspace-offline-verification.md). | Loopback peers cannot prove absence of forwarding. Unary/initial-stream client errors are not universally sanitized; current UI substitutes generic copy. Future callers must preserve that boundary. Old-server interoperability was not independently exercised. | Offline account surface complete with stated review limitations; no live or Workspace-tool acceptance. |
| Supported-scope configuration | Cercano feature owner | `Config.Scopes` is mandatory, explicit and testable; partial/empty grants and expanded required scopes fail closed. The Phase 1 read-only candidate inventory is incomplete and UNAPPROVED; the complete read/write feature/scope inventory remains unsettled. | Define a reviewed supported-feature matrix and pass its full scope union upfront. Cannot enable production login until configured. No administrator privileges are implicitly selected. | Pending configuration; ownership/upfront-consent decisions remain settled. |
| Actual upstream strict token contract | Cercano + upstream MCP maintainer | [Audit and executed probes](google-workspace-phase1-audit.md) pin `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. Actual unchanged code with mocked Google produces 11 failed / 3 passed strict probes: fabricated grants, synthesized/sliding expiry and alternate credential/scope fallbacks. Direct helpers do not establish full HTTP reachability or general persistence safety. | Resolve authoritative trusted grants/expiry/identity metadata source and connection-generation binding through security architecture review; no new protocol/channel/topology chosen. Then isolate adaptation and complete lifecycle/login/refresh/persistence tests. Maintain notices, frozen pins, rebases and review; cost unknown. | Blocking; no auth adaptation or production binding; bounded independent sequential harness review complete with no blocking harness defect; strict acceptance remains blocked. |
| Upstream runtime prerequisites | Cercano release/test owner | User-authorized project-local CPython 3.13.9 / uv 0.9.13, frozen upstream lock: seven imports and 27 provider baseline tests pass. Source-only offline sync succeeds with `--no-install-project`; packaged-install attempt fails on uncached setuptools/wheel build requirements. Earlier absent-dependency observation is superseded. | Use [durable pinned harness](../verification/google-workspace-upstream/README.md); resolve build-cache/package readiness separately without relaxing lock. No real app metadata needed for synthetic probes; genuine metadata remains a live gate. | Source-test readiness established, not wheel/install or strict-contract acceptance. |
| Google registration / verification | Cercano app owner | Client ID is required; no registered credentials supplied, no verification claim made. Scope sensitivity/verification depends on the final supported scope inventory. | Register Desktop app, configure consent branding/test users, assess sensitive/restricted scope verification and any required security assessment. Testing-mode refresh-token lifetime and organization policy may limit use. | Pending external setup and Google approval as applicable. |
| Remote-host callback topology | Cercano host/UI maintainer | Listener is on the server process's `127.0.0.1`; opener is injected. No manual/OOB or remote relay fallback. | Supported topology is browser and Manager on the same desktop only. Remote/container hosts need a separately reviewed local broker/forwarding topology; do not expose callback on all interfaces. | Explicitly unsupported in this unit. |
| Shared credential coordination | Cercano host maintainer | Google-only native-secret adapter and revision-fenced manager paths are implemented: locked bootstrap, conditional login publication, refresh snapshots, request admission, and revision-aware disconnect. Missing coordinated records retain a tombstone revision so disconnect fences pending first login. Legacy/unrecognized records are rejected, not migrated. | Production wiring must route every Google participant through this authority and exclude legacy writers. No other provider is migrated. Retained host wiring through `OpenGoogleStore` is implemented/offline verified; real native-keychain acceptance remains pending. | Implemented coordination/lifecycle slice, not full product acceptance. |
| Private lock authority / platform support | Cercano credential maintainer | Google opts into descriptor-relative no-follow traversal, owner/ancestor/ACL checks, and root-identity validation. Lock files must be private, regular, single-link, and current-user-owned. Darwin tests cover unsafe ancestors, replacement, and ACL rejection. | Symlinked or ACL-bearing authority paths fail closed. Linux is cross-compiled, not runtime-tested. Windows and other unsupported platforms reject Google coordination until audited native equivalents exist. Local filesystem/flock semantics and trusted root/current UID are assumptions. | Explicit platform limitation; other providers' locking behavior unchanged. |
| Refresh rotation persistence failure | Cercano credential owner | Refresh rotations are persisted before returning access tokens; a failed save returns `ErrCredential` without releasing the new access token. Google may already have invalidated the previously stored refresh token. | Repair credential storage and retry; if Google rejects the old refresh token, reauthentication is required. No atomic transaction spans Google rotation and local persistence. | Explicit recovery limitation. |
| Runtime verification | Cercano release/test owner | Offline mock transport, memory-secret, guard, callback-handler and local-loopback tests pass. No real keychain, browser launch, Google HTTP or Workspace API was exercised. Local SDK fake-server HTTP and actual pinned upstream Python code with mocked Google boundaries were exercised separately, not integrated Cercano/upstream HTTP. | Authorized manual desktop acceptance and platform keychain coverage remain necessary; do not interpret Go test success as full integration success. | Outstanding. |

## Current coordination and upstream gates

The earlier foundation assertions that native bootstrap/lock-root selection,
host configuration, validated identity and lifecycle wiring were absent are
superseded. `source/server/internal/hostsvc/credentials/google.go` implements
Google-only native bootstrap and a stable private home-relative lock authority;
`source/server/cmd/cercano/google.go` supplies `OpenGoogleStore` to the retained
lifecycle. Coordinated manager paths are implemented, not categorically rejected.
Raw legacy/noncanonical records remain rejected rather than migrated. All Google
participants must use this authority; no other provider is migrated. Darwin
filesystem/ACL tests are not real native-keychain acceptance; Linux has compile/
vet evidence only, and Windows coordination intentionally fails closed.

The [Phase 1 audit](google-workspace-phase1-audit.md) supplies the recovered pin
and source findings, superseding any missing-audit/pin assertion. Executed
strict probes now confirm failures in unchanged upstream code (11 failed, 3 passed);
the strict patch is not implemented and acceptance remains blocked. Authoritative
trusted metadata and connection-generation binding remain unresolved security
architecture requiring review; no new protocol or topology has been selected. Its read-only inventory is candidate-only,
incomplete and UNAPPROVED, not a final read/write product scope or permission to
sign in. Supported scopes, genuine app registration, Google consent/verification,
production resolver/session wiring and separately authorized live acceptance all
remain gates. Keep Workspace tools disabled until those gates are satisfied.

### Historical integration baseline

The recorded offline baseline reran Google/secrets package tests, focused
`TestDisconnectAbsentKeychain`, and both package race suites with
`GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`; all passed. This is retained historical
foundation evidence, not current host/upstream or live end-to-end acceptance.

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

### Superseding pinned upstream runtime evidence (2026-11-28)

The initial Python 3.14.6 missing-dependency observation is historical, superseded
by authorized project-local CPython 3.13.9 / uv 0.9.13 provisioning with the frozen
upstream lock (blob `0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5`). See the
[durable harness](../verification/google-workspace-upstream/README.md) for exact
artifact pins, provisioning, guard restrictions and interpretation. Recorded
repository-root commands (not rerun for this documentation update):

```sh
bash verification/google-workspace-upstream/run-offline.sh guard-check # expected exit 97; one import-time DNS denial
bash verification/google-workspace-upstream/run-offline.sh imports     # exit 0; seven imports
bash verification/google-workspace-upstream/run-offline.sh tests       # exit 0; 27 passed
bash verification/google-workspace-upstream/run-offline.sh contracts   # exit 1; 11 failed, 3 passed
```

The latter three modes report zero blocked events; contracts have no setup
errors. This is source-only readiness, not installed-wheel acceptance: the
offline packaged build failed because setuptools/wheel requirements were not
cached. Actual pin execution uses mocked identity/service/storage boundaries,
not live Google or integrated HTTP. JWT probes show delegation, not JWT acceptance;
raw/session helper probes and populated proxy-store mocks do not prove full
request-route reachability. Passing identity/close/raw-conversion controls do not
prove general no-persistence, login/refresh exclusion or lifecycle safety. The
Python audit guard is not a native-code/OS sandbox. No auth adaptation or
production binding was made. Bounded independent review reran all modes
sequentially with the same results (27 passed; 11 failed / 3 passed; guard 97;
imports passed), finding no blocking harness defect for sequential use. These
are overlapping probes, not 11 vulnerabilities; absent authoritative attestation
is not proof that live expired Google tokens are accepted. Installed dependency
files/hashes were not independently revalidated. Shared pytest basetemp makes
this harness sequential-only. See `scratch/google-upstream-review.md`. Detailed ignored reports:
`scratch/google-upstream-runtime.md` and `scratch/google-upstream-contract.md`.

## Identity and retained agent lifecycle (2026-11-28)

`config.GoogleWorkspace` is disabled by default. Registered Desktop client
metadata, stable connection, same-desktop topology and approved explicit scopes
(including identity scopes) are required. No defaults silently enable sign-in.
Setup validation runs before opening secrets, browser or Google HTTP. Startup
composition retains one lifecycle using `OpenGoogleStore`; fence cancels work,
and shutdown drains it without revoking the account. Configuration is frozen
until restart. Internal lifecycle/status APIs contain no credentials. The UI/RPC
task remains running and unaccepted; production upstream wiring remains absent.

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

This coordination review preceded the identity/lifecycle and generic HTTP slices
recorded above; its then-outstanding host/identity/transport assertions are
superseded by those slices, not by full integration acceptance. User-surface
acceptance and production Google resolver/session wiring remain outstanding.
Pinned upstream baseline/strict probes have since executed as recorded above;
strict-contract acceptance and broader lifecycle coverage remain outstanding. Windows Google coordination intentionally fails closed.

Evidence records: `scratch/google-coordination-rereview.md`,
`scratch/google-lifecycle-implementation.md`, `scratch/google-lifecycle-review.md`,
`scratch/google-opener-fix.md`, `scratch/google-fixture-update.md`,
`scratch/google-http-implementation.md`, `scratch/google-http-review.md`, and
`scratch/google-http-rereview.md`. Earlier defect findings are historical where
subsequent fixes/re-review are recorded. Reported test results above are retained
verification records, not tests rerun during this ledger reconciliation.

## Historical foundation verification (superseded boundaries)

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
