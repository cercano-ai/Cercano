# Local authentication direction — approved scheme, proposed adapters

2026-11-27. **The user approved pinned mutual TLS with native key storage (macOS Keychain / Windows Credential Manager).** This selects the credential scheme, not every earlier proposal: ECDSA P-256 remains a technical profile pending implementation/security review; the subsequent narrow TLS approval is recorded below. The user explicitly deferred cross-client access management (one Cercano client managing or revoking another client's permission). Lost-key recovery/reset, self-revocation and rollback policy remain unresolved; deferral does not approve their implementation. Approval does **not** authorize live store access, native trials, installation or desktop actions. This document specifies a candidate implementation, not implemented authentication or completed Phase 1 native selection. Read `onboarding.md` for the other settled decisions.

### Approved TLS handshake policy (2026-11-28)

The user explicitly approved **TLS 1.3 with fresh authentication on every
connection and no session resumption initially**. This narrow approval selects
neither additional certificate/lifetime policy nor key generation, renewal,
publication, recovery/reset, native store/listener integration or desktop
permission. No other policy approval or native execution permission is implied.

### Approved narrow TLS policy amendment (2026-11-29)

The user expressly permits **public client certificate disclosure during the TLS
handshake**. The protected broker SPKI pin and cryptographic server proof must
both validate **before any application traffic**, including the HTTP/2 preface
or any RPC. This supersedes the earlier pre-disclosure/client-certificate-callback
ordering requirement, not server authentication. Private keys stay private in
their owning processes/native stores; server-side client authentication, current
enrollment checks and separate desktop authorization remain unchanged. TLS 1.3,
fresh authentication on every connection, no resumption and no early application
data remain required.

This policy approval is not runtime acceptance or permission for blanket
validation bypass, system-root fallback, installations or live trials. It does
not itself enable a runtime switch or production integration; bounded offline
implementation and verification remain governed by the existing approved run. Neither .NET 10 nor .NET 11 acceptance
is proven. Earlier source findings remain historical evidence; their blocker
interpretation is superseded only where it depended on preventing public client
certificate disclosure. Source investigation is a separate task.

### Approved certificate renewal policy (2026-11-28)

The user selected **automatic renewal before expiry using the existing key**, only while enrollment remains valid. Renewal must preserve the pinned public key, installation/client identity, key and revocation generations, and exact consent/grants. It must not rotate keys, extend grants, undo revocation, or repair expired, missing, or inconsistent identities. Failure blocks rather than silently resetting identity. Authoritative enrollment revalidation and fencing at publication remain required; a stale active-enrollment snapshot is insufficient.

This approval selects renewal policy, not a deployed renewal service. Certificate profile, lifetime/lead-time parameters, clock handling, protected publication and native-store integration still require implementation and security review. It grants no additional permission for live credential access, signing, installation, or desktop trials.

### Approved headless caller and explicit target behavior (2026-11-28)

The user approved headless/SSH-controlled Cercano: the caller need not originate in a GUI terminal. An authenticated client with an explicit grant for the chosen desktop may attach from a different caller context, subject to that desktop's OS permissions and readiness. Verify the explicitly chosen desktop; never implicitly choose the active console or require caller/target session equality as authority. A UI launcher is not the broker's lifetime owner.

This is a behavior clarification, not new design/spec or proof of native target validation. Same UID/ASID is not desktop authority; cross-user permission is not approved. Existing execution-location routing is unchanged, with no new remote listener or live trials authorized. Supported native target validation, attachment binding and readiness/invalidation remain unresolved implementation/security proof.

## 1. Settled boundaries and identity model

Same-login processes are trusted within the approved local threat boundary; other users/sessions and remote callers gain no authority from locality or launch context. The approved different-caller-context attachment above still requires authentication, an explicit target-desktop grant and native target validation. Mandatory signed-client admission is not required. Pairing persists. One Enable prompt authorizes screen observation, clicking/background input, typing and bringing windows forward for this client on this computer until revoked; clipboard/future scopes are excluded. Enrollment, consent, grant, OS readiness and operation approval remain distinct. No TCP fallback, second remote listener, privileged broker or host-local model-tool bypass.

Proposed records (versioned, bounded, language-neutral encoding still to specify):

- Durable broker installation ID and public-key/SPKI pin per OS user; durable per-client installation/profile ID, public key and credential generation. Independent CLI/.NET clients do not share a master secret. Durable grant lifetime is not certificate lifetime.
- Native credential account identifies component, role, installation/client and key generation; it contains private-key bytes and an integrity-checked association with those IDs. Dedicated namespace, never host/model credentials. Public certificates may be stored in protected metadata.
- Durable enrolled registry binds client ID to exact public key, installation, status, enrollment transaction and authoritative revocation generation. Certificates, names, executable paths and caller-supplied IDs alone do not enroll a client.
- Ephemeral discovery record binds endpoint, native user/session descriptor, installation, broker incarnation, expected public key, development contract fingerprint and record format. PID is a hint, never authority. A fresh unpredictable incarnation and attachment ID distinguish runtimes/connections from durable pairing.
- Separate consent/grant ledger binds the exact approved bundle, client/key generations, installation and consent transaction. Attachment binds the TLS-authenticated client, OS-validated chosen target session and separately validated caller context, incarnation, negotiated contract and current generations. TLS identity alone is neither native session identity nor consent.

## 2. Discovery, endpoint protection and startup

The broker is shared per OS user and interactive desktop session, not a machine service. Resolve and verify the explicitly chosen target desktop independently of the caller's context; do not require discovery of a caller interactive session as the first step. Never select a desktop merely because it is the active console or appears first. Missing or ambiguous target selection blocks. Lock/logout/session switch invalidates readiness/attachments as appropriate; reconnect never carries a lease across sessions. Durable pairing/grants may survive logout, but each session needs fresh native validation and attachment.

Use separate owner-protected durable state and ephemeral session runtime directories, with a session-scoped launch lock. Under that lock, reread/validate discovery, authenticate an existing broker or launch the installed unprivileged broker and wait boundedly for its publication. A launcher does not own lifetime. Do not kill an incompatible broker, unlink a merely unresponsive endpoint or treat authentication failure as proof it is absent. Stale cleanup needs proof of ownership/incarnation and exclusion of a concurrent live listener. Advisory locking is not access control.

Proposed macOS layout: a component-only directory under the user's Application Support for durable public records, and a short owner-only per-session runtime directory (final root/path-length and session naming unresolved). Directory mode 0700, record/socket 0600; validate owner, type and every mutable path component. Prefer descriptor-relative `openat`/`fstatat`, no-follow opens, exclusive creation and atomic replacement; reject symlinks, foreign owners, unsafe parents and type changes. `runperm_unix.go` is a starting precedent, not race-free production discovery. No socket in an unprotected shared temporary directory. Validate the connected peer as well as the pathname.

Proposed Windows layout: component-only durable state below the user's local application data, with explicit protected DACL and owner checks; no inherited broad access or reparse-point traversal. Pipe name includes installation and native logon/session partition (name alone is not protection). Restrict pipe DACL to the intended logon SID; do not rely only on the account SID, which spans logons. Require local-only creation, squatting/first-instance exclusion and bidirectional peer/session validation. Exact DACL rights, handle access and discovery-path checks remain adapter design work, not selected production configuration.

Bootstrap the first broker pin only from validated owner-protected local metadata under the approved same-login boundary. Publication requires the corresponding native secret to exist and prove possession. Never download a pin or accept an unauthenticated RPC as its source. Existing pin mismatch, malformed metadata or inconsistent secret/registry state blocks; no TOFU overwrite, automatic reset or plaintext fallback. Protection against malicious same-login metadata replacement is outside the approved boundary, not something TLS magically supplies.

## 3. Authentication, enrollment and reconnect ordering

1. Validate local discovery/path protection, the connected native peer/user/caller context, and the explicitly chosen target desktop before permitting application authority. Broker also validates the accepted client and its exact target-desktop grant. Caller context need not equal target context; the supported native validation composition remains unresolved. Any unprovable target is blocked, not downgraded to UID/SID/ASID-only admission.
2. Perform standard pinned TLS over the Unix socket/named-pipe byte stream, with HTTP/2 ALPN for gRPC. Require the approved TLS 1.3; reuse the existing P-256 technical certificate profile without claiming additional policy acceptance. Define certificate profile, validity/renewal and explicit SPKI pin matching before wiring production. Do not trust arbitrary system roots or a certificate subject as local identity; pin validation must also retain certificate profile, purpose, algorithm and validity checks.
3. **Pinned server authentication precedes all application traffic.** Validate the protected broker SPKI pin and cryptographic server proof before any HTTP/2 preface, RPC, application credential or enrollment payload. Public client certificate disclosure during the handshake is permitted by the 2026-11-29 amendment; private keys must not be disclosed. For the initial unenrolled client, use a separately restricted server-authenticated onboarding connection, submit only a public key/transaction after server proof, then require an mTLS connection with that pending key to prove possession. Unknown keys may access only that bounded pending transaction, never normal methods. The server-authenticated leg authenticates the broker only, not the unenrolled caller; its public-key submission is not enrollment approval or a desktop grant. The subsequent pending-key mTLS leg must match the exact recorded pending key/transaction and complete possession verification before any enrollment commit. Normal enrolled connections must never share a blanket unknown-certificate acceptance callback with bootstrap; routing and RPC allowlisting must remain closed even before attachment. No bearer secret or custom signing-challenge protocol is needed. The exact pending-key handoff, expiry, rate bounds and concurrency binding are still design work.
4. For enrolled connections require client certificate possession **and** exact active registry membership/key generation/status. An otherwise valid self-signed/CA-valid certificate is insufficient. Never authorize by a claimed client ID or a global `verified` flag. Associate authenticated transport identity with each RPC; check registry/revocation again at attachment and dispatch, including long-lived streams.
5. Bind the one displayed Enable decision to the designated authenticated transaction connection, client key/ID, installation, native session, incarnation, exact four-scope bundle and current generations. Deduplicate concurrent decisions; arbitrary IPC `approved=true` is not provenance. Keep enrollment, consent and grant commits separate. Interrupted commit stays disabled; recovery may complete only already-authorized bookkeeping for the exact transaction, with revocation winning.
6. On **every** new underlying transport, including gRPC automatic redial, redo native checks, pinned server validation and client authentication; require a fresh attachment/compatibility exchange. Require initially disabled session tickets/resumption (and no early application data); do not let resumed TLS skip current registry checks. A durable channel object is not an authenticated transport. Transport loss discards attachment and leases; retained operation IDs reconcile unknown outcomes without replaying input. Fence authorization-to-dispatch against revoke/detach/session/readiness changes.

### Closed bootstrap/store states

| Observed state | Allowed outcome |
|---|---|
| Genuinely absent broker identity, no contradictory metadata/tombstone | Explicit initial provisioning under protected startup coordination; no desktop authority |
| Genuinely absent client identity | Explicit Enable may begin pending enrollment; no implicit desktop grant |
| Usable secret + matching protected metadata + active registry | Authenticate, attach freshly, then evaluate separate consent/grant/readiness/operation approval |
| Locked, denied, interaction-required or unavailable store | Actionable blocked state; no replacement identity/file fallback |
| Partial write, missing secret with existing metadata, orphan secret, corrupt/incompatible record | Disabled/inconsistent state; no auto-repair that mints authority |
| Revoked identity/grant, changed broker pin, stale generation, restored/uncertain state | Refuse stale authority; no automatic re-enrollment/regrant/reset |

Status uses non-secret attributes where possible, not reading every private key to render a list. Only genuine native not-found is absence; all other errors retain their category. Absence alone cannot establish that a previously revoked identity never existed.

## 4. Native credentials: at rest versus in-process

**Native store at rest; not “keys never leave the store.”** The repository's generic-password/WinCred APIs return byte blobs into process memory. Proposed software private keys are loaded into their owning Go/.NET process for TLS signing. Minimize lifetime/copies, release native buffers and clear mutable buffers where feasible; Go/.NET garbage collectors and TLS objects prevent a promise of complete zeroization. Do not send private key material over IPC/network, or put it in logs, errors, traces, crash diagnostics, argv, environment, clipboard, config or plaintext files. Disable secret-bearing diagnostics/dumps as far as the shipping platform permits. Certificates/public keys are not private material. Nonexportable Secure Enclave/TPM/CNG keys are **not assumed**; adopting them would need different signer integration and review.

### macOS proposed API path

Repository-backed baseline: `source/server/third_party/keyring/keychain.go:162–219` creates generic-password items with service/account/data, accessibility and synchronization controls; its Get path returns data bytes. Restrict backend to Keychain, use a new component service namespace, distinct role/client/generation accounts, explicitly non-synchronizable storage and proposed unlocked-only accessibility. Locked/denied is blocked, not missing. Preserve the local Darwin error patch documented in `README.cercano.md`; do not silently adopt upstream behavior that collapses denial to absence.

A component-owned Go cgo or .NET P/Invoke adapter can target Security.framework `SecItemAdd`, `SecItemCopyMatching`, `SecItemUpdate`, `SecItemDelete`, with `kSecClassGenericPassword`, service/account selectors and `kSecReturnData` only when signing needs the key. Repo cgo precedent for `SecItemCopyMatching`/CoreFoundation release exists at `source/server/cmd/cercano/credential_acceptance_darwin.go:6–26` (inspection only; **do not run that host-credential probe**). Exact query flags, error translation, CoreFoundation ownership and .NET marshaling still require SDK review. Stable signing/upgrade access and no unexpected prompts are native test gates; `KeychainTrustApplication` is not proof of cross-binary access. Each executable owns its own key; exchange public material only.

### Windows proposed API path

Repository-backed baseline: `source/server/third_party/keyring/wincred.go:41–81` reads/writes/deletes generic credential blobs. New dedicated prefix/service/account encoding must agree across Go/.NET. Proposed direct native mapping is `CredReadW` / `CredWriteW` / `CredDeleteW`, `CRED_TYPE_GENERIC`, `CREDENTIALW.CredentialBlob`, and `CredFree` after reads; propose local-machine persistence under the current user rather than roaming, to survive broker restart/logout. **Those exact WinCred declarations/persistence defaults were not verified against an installed Windows SDK here**; wrapper `cred.Write()` alone proves none of them. Verify credential-size limits against chosen private-key encoding before selecting the adapter. Do not enumerate to infer absence: `Keys()` suppresses enumeration errors. Map only native not-found to absent. Use the owner's token, not a pipe impersonation token, for store operations; never turn the broker into a credential-export service.

Credential Manager and an account DACL are not per-application isolation. No DPAPI file fallback or hardware nonexportability claim. .NET P/Invoke needs reviewed structure layout, Unicode, buffer ownership and error preservation; there is no established component adapter yet.

## 5. Native peer and interactive-session API candidates

Evidence below is static source, **not native execution**. Cached dependencies are already present under `verification/computer-use-transport/.cache/gomod/` and were inspected without installing. No SDK headers were found inside this worktree. This bounded task did not search outside the worktree; therefore no installed SDK declaration/availability claim is made. Unverified calls below are candidates to inspect against the target SDK, not invented verified interfaces.

### macOS

- Cached `golang.org/x/sys@v0.37.0/unix/syscall_darwin.go:486–493` implements `GetsockoptXucred(fd, SOL_LOCAL, LOCAL_PEERCRED)`; `zerrors_darwin_arm64.go:935–940` includes `LOCAL_PEERPID` and `LOCAL_PEERTOKEN`. Use connected-socket credentials to establish peer UID; verify structure version/groups and all failures. `LOCAL_PEERPID` is a diagnostic/race-sensitive hint, not an authenticated application identity or session proof.
- Proposed stronger session route: obtain the kernel peer audit token via `getsockopt(SOL_LOCAL, LOCAL_PEERTOKEN)`; use `audit_token_to_euid` and `audit_token_to_asid` to inspect peer user and audit context separately from the broker's independently validated, explicitly chosen target desktop. Equality with the caller's session must not be an admission requirement or desktop authority. **Token layout, conversion symbols, supported OS versions, bidirectional socket availability and audit-session-to-GUI-session equivalence are unverified here.** `SessionGetInfo` (Security/AuthSession) and `CGSessionCopyCurrentDictionary` (CoreGraphics) are candidate local-session/readiness queries, not proven peer-binding APIs. Console UID alone and `getsid(pid)` do not establish the required GUI session. Select and review this route before calling session discovery specified/completed; if unavailable, block rather than infer from a PID/name or TLS certificate.
- Go would use `SyscallConn` plus reviewed x/sys/native shim; .NET would use the connected Unix socket handle plus a small reviewed native shim/P/Invoke. Signed-application admission is not required; code-signing/TCC attribution is a separate shipping concern.

### Installed macOS SDK declaration check (2026-11-27)

A bounded delegated source-only check used `xcrun --show-sdk-path`, returning `/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk`. Relative to that root, `usr/include/sys/un.h:82–95` declares `LOCAL_PEERTOKEN` (retrieve peer audit token); `usr/include/bsm/libbsm.h:1482–1493,1552–1563` declares `audit_token_to_euid` and `audit_token_to_asid`, available on macOS 10.8+. `System/Library/Frameworks/Security.framework/Headers/AuthSession.h:128–148` declares `SessionGetInfo`; `System/Library/Frameworks/CoreGraphics.framework/Headers/CGSession.h:19–51` declares `CGSessionCopyCurrentDictionary` (macOS 10.3+) and caller window-server-session keys, but no audit-session-ID key.

Crucially, `AuthSession.h:46–58` says related session concepts are not necessarily congruous. These declarations do not establish an authoritative peer audit-session-to-current-GUI-session mapping, unlocked readiness, socket direction/version behavior, token ABI validation or race-safe invalidation. The earlier candidate's declaration uncertainty is narrowed by this check, not its runtime/security proof. No native session API, credential store or desktop action was executed.

A follow-up six-call source check confirmed that `AuthSession.h:128–139` documents caller security-session lookup, but not numeric identity/conversion with audit ASID. `sessionHasGraphicAccess` (`:92–96`) describes graphics availability, not foreground/unlocked readiness. `bsm/audit_session.h:120–128` describes audit UPDATE/END/CLOSE events, not lock/foreground-switch events. The attempted audit-flags inspection failed because `rg` was unavailable; those flags remain unverified. No native session API was executed. A native probe can test observed socket/session behavior but cannot by itself prove a supported security contract or transition safety.

### Windows

- Cached x/sys `windows/syscall_windows.go:171–174,311` declares `GetNamedPipeClientProcessId`, `GetNamedPipeServerProcessId`, `ProcessIdToSessionId`; `security_windows.go:506–516,627–630,708–723` supplies token information classes, `OpenProcessToken`, `RevertToSelf` and user/groups access. Proposed client validation opens the OS-reported server process with minimal query rights and inspects its token; proposed server validation uses the connected pipe's client security context. PIDs alone remain race-sensitive: hold/query the corresponding native handle, fail on exited/unqueryable peers and review the PID-reuse window.
- Candidate server path: bounded `ImpersonateNamedPipeClient`, `OpenThreadToken`/`GetTokenInformation` for `TokenUser`, `TokenGroups` logon SID, `TokenStatistics.AuthenticationId` and `TokenSessionId`, then **always** `RevertToSelf` before further work. Validate account, logon identity and caller context separately from the broker's explicitly chosen target desktop and independently verified readiness; caller/target equality alone is neither required by the approved behavior nor sufficient authority. The supported composition for different caller contexts remains unresolved. The impersonation call's declaration/availability and safe acquisition order are unverified here; do not perform unbounded reads or application work while impersonating. Go requires OS-thread pinning; .NET requires equally explicit thread/token lifetime control. Failed reversion is fatal to that execution context.
- Proposed native fallback implementation for reviewed pipe creation is `CreateNamedPipeW` with explicit `SECURITY_ATTRIBUTES`, `PIPE_REJECT_REMOTE_CLIENTS`, byte-stream/overlapped behavior and first-instance exclusion. The **inspected** cached go-winio v0.6.2 `pipe.go:333–407,489–520` instead uses `NtCreateNamedPipeFile`, rejects remote clients and selects `FILE_CREATE` for its first handle; it accepts SDDL via `PipeConfig.SecurityDescriptor`. Retain these protections if adapting it; do not claim it lacks remote rejection, or that default protection is sufficient. Review requested client access rights (including pipe-instance creation), exact logon-SID DACL and access to accepted pipe handles before selection. The fixture's `ListenPipe(endpoint, nil)` is explicitly test-only.
- Interactive-session ID alone is not the entire logon/desktop proof; RDP, fast user switching, disconnected sessions and secure desktop require explicit blocked/readiness outcomes. Neither TLS possession nor account SID allows cross-session control, elevation or secure-desktop bypass. Exact native binding remains unresolved design, with later Windows native tests separately required.

## 6. Go / .NET integration path (not implemented)

Use component-owned adapters in independent `source/computeruse`, not imports of server `internal/secrets` or a copied host dependency graph. Share certificate/key serialization, account naming, SPKI pins, registry semantics and closed error categories, not private keys. Existing local stream fixtures establish shape only (`local_darwin.go`, `local_windows.go`); keep them unchanged.

Proposed Go path: protected native dial/listen -> peer/session inspection -> `crypto/tls` handshake -> gRPC transport credentials -> per-transport authenticated identity -> fresh attachment. Use `tls.Config` pin/certificate callbacks (`VerifyConnection`, client certificate selection), mandatory client certificate verification for normal connections, registry checks and `SessionTicketsDisabled`/no client session cache initially. A restricted bootstrap listener mode on the **same local endpoint**, not a second remote listener, must separate onboarding-only unknown/pending keys from enrolled methods. Review custom gRPC `TransportCredentials`/`AuthInfo` wrapping where native peer context must travel with TLS; never use `insecure.NewCredentials()` or a once-per-channel verifier.

Proposed .NET path: `SocketsHttpHandler.ConnectCallback` returns the validated raw Unix `Socket`/`NetworkStream` or `NamedPipeClientStream`; normal HTTPS/HTTP2 handler TLS uses reviewed `SslClientAuthenticationOptions`/certificate selection and pinned remote-certificate validation. Alternatively explicitly managed `SslStream` requires a reviewed gRPC HTTP/2 integration—do not double-wrap TLS. Load native blob only into an ephemeral `X509Certificate2`/private-key representation (no file/PFX password export workflow); exact import/storage flags, ECDSA support and runtime TLS resumption controls are **unverified engineering choices**. Require protected broker SPKI pin and cryptographic server proof validation before all application traffic (including the HTTP/2 preface/RPC); public client certificate disclosure during the handshake is permitted. Verify this application-traffic gate and all unchanged TLS requirements on the selected runtime before acceptance; neither .NET 10 nor .NET 11 is accepted by this note. No blanket “accept any cert” callback. Every pooled/reopened connection gets native/TLS verification and new attachment gating; HTTP retries must not replay side effects. No .NET native secret/TLS adapter has been selected or proven by the existing generated consumer.

`modelhost/ensure.go:77–145` supplies the invariant that server verification precedes credential-bearing calls and redial cannot bypass it. Reuse that invariant, not TCP, HMAC, its insecure gRPC credentials or its replacement/fallback behavior. `filelock` is advisory only; it cannot protect discovery paths or make a native-secret/metadata transaction atomic.

## 7. Remaining blockers versus later native test gates

**Actual design/security blockers:** select race-safe macOS peer audit/interactive-session binding and Windows logon/desktop-token binding; finalize endpoint roots/DACL/handle access, certificate profile/renewal and pin rules, pending-key/consent connection provenance and concurrency bounds, registry/secret transactional reconciliation and dispatch fencing. Deferred feature: cross-client access management (one Cercano client managing or revoking another client's permission) is not in scope for implementation now. Product-policy decisions still open: lost-key/reinstall/broker-replacement recovery/reset, self-revocation, rollback/restored-state handling and tombstone retention/resource bounds. Deferring cross-client management approves neither recovery/reset nor self-revocation implementation. Until resolved, inconsistent/changed state is blocked, not repaired. Atomic rename is neither anti-rollback nor a transaction across native stores and files. No remaining question about **whether** to use pinned mTLS/native stores.

**Native test gates after reviewed implementation and separate authorization:** real other-user/session/remote refusal, endpoint squatting/races, locked/denied/not-found mapping, Go/.NET pinned server proof before application traffic and reconnect/registry revocation, two-client continuity, signing/upgrade access, logout/RDP/switch/lock transitions, crash/recovery and supported rollback behavior. Shipped macOS Keychain/TCC paths and native Windows ACL/session behavior cannot be proved by source inspection or cross-compilation. No live store access or native trial is authorized now; none was performed. Phase 1 local-auth item remains partial while native API selection is unresolved.

## Implementation status — bounded certificate crypto core (2026-11-28)

`source/computeruse/localauth/certificate.go` now implements only local certificate
cryptographic validation and same-key renewal **timing assessment**, with real
in-memory x509 tests in `certificate_test.go`. The named initial
`ProfileP256SHA256` (`local-self-signed-p256-sha256-v1`) implements the proposed
ECDSA P-256/SHA256 profile pending security and integration acceptance; it does
not settle production lifetime, lead defaults, clock/rollback policy or native
integration. No lifetime or renewal-lead default is selected.

The core requires an exact independently caller-protected SPKI DER pin, a
self-issued/self-signature-verified non-CA leaf, sole role-specific EKU and
only digitalSignature usage, no unhandled critical extensions, and explicit
nonzero increasing validity with `now >= NotBefore && now < NotAfter`. Malformed
or trailing DER fails closed. Renewal assessment compares an existing signer's
public key without signing, requires explicit positive lead shorter than
lifetime, and reports only not-due/due for currently valid certificates. Static
errors and redacted pin formatting expose no certificate/client diagnostics.

Neither result is renewal approval or current enrollment authority. Callers must
load current authoritative enrollment and atomically revalidate enrollment,
identity/pin, key/revocation generations, validity and unchanged consent/grants
at publication; an active boolean or stale snapshot is insufficient. The approved
automatic same-key pre-expiry policy above is preserved, not implemented as a
service. No issuance, scheduler, registry, native store, transport, disk
publication or grant mutation is included. No live APIs, stores, network,
installation or binary signing were exercised. Offline
`go test -race ./localauth -count=1 -timeout=60s` and `go vet ./localauth` pass
with downloads disabled. This is not authentication integration, native platform
acceptance or Phase 1 completion; all existing broader gates remain.

## 8. Documentation-only inspection record

Parent note: the delegated investigation was stopped after exceeding its bounded documentation scope and returned no completed findings report. The parent read the retained document and approval updates; API citations below remain source-oriented candidate work product, not independently verified platform evidence. No Phase 1 completion is claimed. `retention-direction.md` was separately authored by the parent as an unapproved proposal.

Read-only `git status --short --branch` and `git rev-parse HEAD` confirmed branch `feat/computer-use-components`, HEAD `ebc0f61811074ad0f7d9c41954c2aa227e795af1`. At this continuation's inspection, both this document and `onboarding.md` already had working-tree modifications; these were retained, not reset. An unrelated untracked `retention-direction.md` was also listed in the effort directory and was left untouched. Read `AGENTS.md`, effort spec/plan/onboarding/auth direction and inspected repository/cached source evidence. `find . -name SecItem.h -o -name wincred.h -o -name AuthSession.h -o -name AGENTS.md` found only the root `AGENTS.md`; this is not an inventory of SDKs outside the worktree. `git diff --check` passed. Only this document and `onboarding.md` are edited; no spec/plan/source/fixture edits, tests, network, installs, store access, OS changes, desktop actions, commit or push in this continuation.

## Bounded stream TLS adapter (2026-11-28)

`source/computeruse/localauth/handshake.go` adds client/server TLS handshakes over
injected **already-protected** connected streams, not native dial/listen or gRPC
credentials/service wiring. It reuses `ValidateCertificate` and its exact
protected-SPKI/role/profile/validity checks; there is no system-root or plaintext
fallback. TLS is fixed to 1.3, ALPN to h2, tickets disabled, client cache absent,
and resumed states rejected. Every server handshake calls the injected current
trusted enrollment lookup; unknown, revoked and key-mismatched clients fail.
The lookup is not itself a registry implementation or proof of freshness.

Historical implementation evidence (the stronger callback ordering below is not
required by the 2026-11-29 amendment):

Installed Go 1.26.3 source inspected through `go doc -u -src`:
`clientHandshakeStateTLS13.handshake` calls `readServerCertificate`, then
`readServerFinished`, then `sendClientCertificate`. The first performs pinned
certificate verification and CertificateVerify signature validation; the second
validates Finished; only the third calls `getClientCertificate`. Thus the
certificate callback follows both server identity validation and possession
proof, not merely `VerifyConnection` (which alone runs before proof completion).
Real net.Pipe rejection tests instrument the client certificate callback for
wrong pin, role, expiry, malformed certificate and invalid server proof.
This ordering must be rechecked on Go/runtime upgrades; no .NET claim is made.

An explicit positive handshake timeout bounds stream I/O and context; failure
closes the owned raw stream, success clears its handshake deadline and transfers
ownership of the TLS connection. Trusted clock/signer/registry dependencies must
be bounded and callbacks must honor context: Go cannot forcibly interrupt a
blocked injected function. Errors are static/redacted. Successful client TLS
completion is not acknowledgment that the server admitted the client.

Handshake identity is **not desktop permission or dispatch authority**. Protected
native endpoint/peer checks, enrollment-source freshness, identity/generation
binding, fresh attachment, exact target grants and atomic revocation-to-dispatch
fencing remain trusted composition obligations. No service resolver, native
listener/store, bootstrap, renewal, generation, publication or desktop route was
added. Existing certificate-profile security/integration gates remain unchanged.

Verification for this slice (2026-11-28), using `scripts/common.py` offline
cache/environment settings (`GOPROXY=off`, `GOSUMDB=off`, local toolchain):
- `go test -race ./localauth -count=1 -timeout=60s`: PASS.
- `go vet ./localauth`: PASS.
- `python3 -B source/computeruse/scripts/verify.py`: PASS, including full Go
  race/vet, repeat generation checks, locked offline .NET restore/build and
  shared-vector checks. This is not native/platform or desktop acceptance.
- Synthetic net.Pipe cases cover success, server pin/role/expiry/malformed/proof
  rejection before client certificate callback, unknown/revoked/mismatched client
  registry admission, wrong client role, local signer mismatch, cancellation and
  timeout cleanup, ownership/deadline clearing, refusal of non-mutual TLS, static
  errors, disabled tickets/cache and repeated fresh enrollment. Resumed-state
  rejection is also checked directly; no issued-ticket PSK attack harness is
  claimed because this adapter never issues tickets.

Retained worktree: `wt-computer-use-components`, branch
`feat/computer-use-components`, HEAD
`5db9f38c3f2c9b7c4ed8499435633167a38384cd`. No commit/push/land or native
operations were performed; spec/plan and unrelated work were not changed.
