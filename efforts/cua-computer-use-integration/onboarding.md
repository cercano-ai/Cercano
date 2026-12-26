# Local computer-use onboarding clarification and next slice

2026-11-27. **Same-login trust boundary and pinned mutual TLS/native storage approved; production adapters remain implementation work.** This supplements the existing effort without editing `spec.md` or `plan.md`. Read alongside `foundation-verification.md`: its parent verification supersedes the older foundation inventory's transport/tooling status. Historical source-only evidence below is not a claim about this revision; see sections 7–8 for bounded implementation and test records.

## 1. User direction now recorded

- **Approved trust boundary:** other programs running under the same OS login are trusted, rather than requiring mandatory signed-client admission. Defending pairing credentials or consent against malicious software under that same login is outside this boundary; do not request this threat-model decision again. This does not trust another OS user/session or any remote caller, make labels authenticated identities, remove pairing authentication, or turn locality into a desktop grant. OS endpoint/session protections and native credential protection remain required. Signing remains relevant to distribution, OS permissions and upgrade continuity, not a mandatory client allowlist.
- **Approved:** remember local client pairing across broker restart. An ordinary restart must not require pairing again. Durable client identity is distinct from a connection, broker process incarnation, interactive desktop session and an operation ID.
- **Required experience:** enabling computer use is **one clear application prompt and go**, not separate user-facing enrollment and desktop-grant ceremonies. CLI and a future desktop UI use the same underlying semantics. Automatic local provisioning replaces manual credential copying, token pasting, editing config, or configuring Cua/MCP.
- **Separate internally:** enrollment authenticates a local client; a desktop grant authorizes explicitly disclosed operations. One UI confirmation may initiate both transactions, but enrollment alone, same-user locality, a workspace permission, or existing W/X modes must never imply a desktop grant.
- **OS requirements still apply:** the application cannot bypass macOS Accessibility/Screen Recording, Keychain authorization/unlock, or Windows session/privilege/security restrictions. Explain required OS steps in the same onboarding flow, report readiness honestly, and resume after they are satisfied. “One application prompt” is not a promise of one total OS interaction or working control before required grants exist.
- **No silent broadening or regrant:** pairing/reconnect/restart/update must not add capabilities, reset denial/revocation, or silently re-enroll a revoked identity. Explicitly enabling again can initiate a fresh, clearly scoped user decision; merely reconnecting cannot. OS revocation must not trigger an automatic grant loop.
- **Remote authority remains separate:** remembered local credentials do not enroll an executor with a host, authorize a conversation, provide operation approval, or validate caller-supplied remote labels. Later routing remains owned by `efforts/client-side-tool-execution` and uses its authenticated selected-executor channel only.

**Additional explicit user approval (2026-11-27):** one Enable prompt covers screen observation, clicking/background input, typing, and bringing windows forward. Permission persists **for that client on this computer until revoked**. Clipboard and future capabilities are excluded; OS/session readiness and separate operation approval still apply. Durable permission survives broker/runtime changes and logout, but does not authorize cross-session access without a fresh authenticated attachment to the explicitly chosen, natively validated target desktop, with its grant and OS permissions; caller context may differ. Consent and grant remain separate; same-login trust does not imply consent.

Scope and lifetime are now resolved, not inferred from low-friction UX. Key format, recovery/reset policy, retention bounds and production bootstrap/consent-validation mechanics remain implementation/security work. Bootstrap no longer needs a signed-client or malicious-same-user isolation boundary.

**Authentication approval (current user direction, 2026-11-27):** pinned mutual TLS with native key storage (macOS Keychain / Windows Credential Manager) is approved. This is not approval of every proposal: ECDSA P-256 remains a technical recommendation; TLS 1.3, fresh authentication and no resumption were subsequently approved; recovery/reset, cross-client management authority and rollback remain open. Live store access and native trials are not authorized. See `local-auth-direction.md` for the concrete proposed transport/discovery/credential/endpoint design, source evidence, unverified API candidates and remaining blockers. Native peer/session adapter selection remains unresolved, so Phase 1 local-auth specification is partial, not complete.

### Approved headless/SSH behavior (2026-11-28)

Headless/SSH-controlled Cercano is supported; a caller need not originate in a GUI terminal. An authenticated client with an explicit grant for the chosen desktop may attach from a different caller context, subject to that desktop's OS permissions and readiness. Resolve and verify that explicitly chosen desktop, never implicitly select the active console or require a caller interactive session first. The UI launcher does not own broker lifetime.

This clarification is not new design/spec, native target-validation proof, cross-user permission, a new remote listener, an execution-location routing change, or approval for live trials. Same UID/ASID is not authority. Supported native target validation, caller/target attachment binding and readiness/invalidation remain unresolved implementation/security proof; production native authorization remains gated.

## 2. Source evidence and what can actually be reused

All paths below are relative to the worktree. Line ranges identify inspected source, not runtime proof.

| Source | Concrete precedent / limit |
|---|---|
| `efforts/cua-computer-use-integration/spec.md:19–23,37–41,71–85` | Direct local clients have separate grants; broker is per OS user/interactive session; OS security and endpoint authentication remain mandatory. |
| `efforts/cua-computer-use-integration/foundation-verification.md:5–23,25–46` | Native Unix socket / named pipe direction approved; macOS Go/.NET fixture passed in prior parent verification. Windows cross-compilation is not native Windows acceptance; production auth/storage/grants remain open. No rerun here. |
| `verification/computer-use-transport/local/local_darwin.go:9–12` and `local/local_windows.go:9–13` | Existing reusable stream interoperability shape. Windows listener passes `nil` pipe configuration and explicitly says test-only: **not** production ACL/authentication code. |
| `source/server/internal/secrets/secrets.go:19–30,49–83,85–110` | Small injectable store interface, memory fake, missing-vs-failure distinction, attribute-only presence listing, generic-password storage. It is host cloud-credential code under `internal`; a sibling component cannot import it and must not reuse its `cercano` service namespace or credentials. |
| `source/server/internal/secrets/missing_test.go:17–29` and `source/server/third_party/keyring/README.cercano.md:9–24` | Denied/interaction failures must not become “missing credential.” Server uses a local Darwin error-preservation patch; adopting upstream unpatched code in a new module would lose this fix. |
| `source/server/internal/enterprise/keychain_darwin.go:12–17,19–32` | Separate service namespace, explicit Keychain backend restriction, small adapter. Useful isolation convention, not an approved broker policy. |
| `source/server/third_party/keyring/config.go:4–28,66–67` and `keychain.go:25–39,162–219` | Backend allowlist, trust/accessibility/synchronization controls, generic-password Keychain items and access-list construction exist. `KeychainTrustApplication` is not a verified multi-binary ACL or a promise of no OS prompt. |
| `source/server/third_party/keyring/wincred.go:21–38,41–54,65–81,84–100,104–106` | Windows generic Credential Manager get/write/delete and prefix/service/account naming. `Keys()` suppresses enumeration errors; do not use it to decide missing identity or silently create replacements. Neither this source nor namespace separation proves per-application isolation from another process running as the same user. |
| `source/server/scripts/codesign-if-available.sh:2–15,73–87` | Stable macOS signing identifier is an existing Keychain continuity convention. Optional/ad-hoc developer signing is not release identity, notarization, TCC attribution, or proof that broker/helper upgrades retain OS grants. |
| `efforts/client-side-tool-execution/spec.md:41–53` | Host credentials stay host-local; authorized executor/conversation/workspace/original-call binding is a distinct trust boundary. |

No external research/network was used. Platform adapter behavior below is a concrete design candidate based on these repository precedents; native access rules and .NET bindings still require source/API review and controlled platform verification. This is not a claim that the repository already has a cross-language credential library or authenticated local enrollment.

## 3. Proposed local flow (review candidate)

1. Resolve and verify the explicitly chosen target desktop, then discover or launch its installed broker; the caller need not have an interactive session or share the target's context. Missing or ambiguous selection blocks; do not default to the active console. Check endpoint ownership and expected server identity before submitting any enrollment material. A launcher is not privileged and does not own the broker's lifetime. No TCP fallback, administrator service, second remote listener, or killing an incompatible active broker.
2. Read non-secret identity metadata first. Existing usable pairing takes the reconnect path. A missing, locked, denied, corrupt, incompatible or revoked record has a distinct outcome; errors never silently cause a new identity. Do not open/read every secret merely to render status.
3. On explicit first enable, show one application confirmation identifying the local client, selected desktop, exact requested capability set, what observation/input/foreground control means, stop/revoke controls, and applicable vision-processing destination. Wording must not imply local-only inference. Enrollment is automatic plumbing, not a second “pair this client?” dialog. Disclose the exact approved bundle and client-on-this-computer persistence until revoked; exclude clipboard and future capabilities.
4. Generate/provision credentials locally using a reviewed authenticated bootstrap, then commit the enrollment and separately scoped desktop grant authorized by that confirmation. No credentials in terminal output, clipboard, command line, URLs, environment, ordinary configuration or diagnostic logs. No application prompt may be accepted just because an arbitrary IPC caller says the user clicked Yes.
5. Use a recoverable staged transaction: enrollment may become durable before grants, but desktop operations stay disabled until the grant commit is durable and authorization is checked. Store failure cannot acknowledge successful onboarding. After crash/failure, reconciliation may finish already-authorized bookkeeping for the exact pending transaction, never mint a new grant decision. Revocation/generation change wins over pending work.
6. Check OS readiness separately; show the OS-required action and blocked state, not fabricated success. Grant only the intersection of local policy, requested/approved scope, current desktop/session, operation approval where required, and currently available OS capabilities. A new feature or OS grant becoming available is not permission to expand that intersection.
7. Reconnect with the existing pairing after broker restart. Establish a fresh connection/session/incarnation and discard stale leases/attachments; pairing is not a retained control lease. Resolve interrupted operations through records, never replay input. Retain the exact approved durable grant for this client on this computer until revoked, but require a fresh validated authenticated attachment for the current runtime and interactive session. A persisted grant alone never provides cross-session access.

Suggested state separation (names illustrative): `Identity = absent / usable / unavailable / revoked`; `DesktopAuthorization = none / scoped / denied / revoked`; `OSReadiness = ready / needs-user-action / unsupported`; `Attachment = disconnected / current`. “Paired” must not collapse these into `enabled=true`.

## 4. Concrete credential and identity candidate for security review

### Shared model

**Selected scheme: pinned mutual TLS with per-client proof-of-possession key pairs and native storage**, with broker trust pinned separately, rather than one shared bearer token. Use standard TLS, not a custom signing challenge. ECDSA P-256 remains a technical recommendation; TLS 1.3 with fresh authentication and no resumption is approved. The 2026-11-29 narrow amendment permits public client certificate disclosure during the handshake, but requires protected broker SPKI pin and cryptographic server proof validation before any application traffic, including HTTP/2 preface/RPC. Private keys, server client authentication and desktop authorization remain protected and unchanged. Neither .NET 10 nor .NET 11 runtime acceptance is proven; no bypass, system-root fallback, runtime switch/installation, code change or live trial is authorized. See `local-auth-direction.md` and `dotnet-macos-tls-findings.md`. Certificate profile, pin checks, renewal and channel/session/attachment integration still need implementation/security review; recovery/reset and management authority remain open. The detailed candidate and its evidence are in `local-auth-direction.md` sections 1–7.

- A durable random broker installation identity and trust key persist across broker process restarts. A fresh unpredictable broker incarnation and attachment identity distinguish each runtime. Endpoint paths and process IDs are discovery hints, not identities or trust roots.
- Each local client installation/profile has its own random client ID and credential generation/key reference. CLI, .NET harness and future desktop app do not share a global client secret. Display names, executable paths and bundle IDs are labels until independently verified. Reinstall/profile reset is not automatically the old client.
- Broker enrollment registry stores the client's public key, verified application provenance (if supported by the approved threat model), status/revocation generation and enrollment transaction ID. Client metadata stores expected broker identity/public key and its own non-secret key reference. Private keys are protected **at rest** in native stores; generic-password/WinCred blobs are read into the owning process for TLS signing. “Keys never leave the store” is therefore not the guarantee. Private material must never go over IPC/network or into logs, traces, diagnostic dumps, argv, environment, clipboard, ordinary configuration or plaintext files; only public certificates and protocol proofs are exchanged. Nonexportable hardware keys and complete process-memory zeroization are not assumed. Never place host/executor/model credentials in this component namespace.
- Fresh mutual possession proof must bind the negotiated contract, both peers, user/desktop context and connection/incarnation, and reject replay/substitution. A pinned broker key does **not** solve first-use trust; bootstrap must establish initial pairing under the approved same-login boundary, not claim protection from a malicious same-login process.
- Keep an explicit scoped grant ledger separate from enrollment. A grant references client identity/generation, scope, desktop/session constraints, consent decision and revocation generation. Restoring an enrollment record cannot reconstruct a deleted grant. Missing/corrupt authorization state fails closed; no “default allow” repair. Retain revocation information across ordinary restarts; rollback/reset recovery policy still needs review.
- Store non-secret registry/metadata under a dedicated per-user component state directory, separate from the ephemeral per-desktop endpoint. Use transactional replacement/locking, validated ownership, and no symlink-following shortcuts on macOS; explicit user-restricted ACLs on Windows (Unix mode bits are not a Windows ACL). Consistency between native secrets and metadata requires recovery tests; atomic rename alone is not a two-store transaction or anti-rollback protection.

### macOS candidate

Use login Keychain generic-password items under a new dedicated service namespace (illustrative: `cercano-computer-use`; not a release identifier). Accounts distinguish broker trust key and each client/profile key. Allow **only** the Keychain backend, disable synchronization explicitly, and propose unlocked-only accessibility pending lifecycle review. A locked/denied/unavailable Keychain produces an actionable blocked state, never a file-store fallback or silent key replacement.

Prefer each executable owning its own secret, with only public verification material exchanged; do not broaden Keychain access so unrelated clients can read a shared master credential. Follow the existing stable signing-identifier convention, but verify actual store access and upgrade continuity for shipped CLI, broker and desktop binaries, without introducing a signed-client admission requirement. The repository's `KeychainTrustApplication: true` alone is insufficient evidence. The helper should not receive client pairing keys. Signed broker/helper launch-path Accessibility and Screen Recording attribution remains a separate gate from Keychain access.

For transport, use a validated owner-only runtime directory and socket, verify peer user/session, defend against stale socket replacement and symlink attacks, and authenticate the broker rather than trusting its pathname. Same UID authenticates an OS principal, which is the approved local trust boundary, not a signed application. Mandatory signed-application admission is not required. Kernel peer audit/session information may still be needed to validate the native session; that is distinct from code-signature allowlisting and TLS identity. A claimed bundle ID or PID is still only a label; validate OS peer/session information and pairing possession.

### Windows candidate

Use **user-scoped Windows Credential Manager generic credentials** with a dedicated prefix/service and per-broker/per-client accounts, following the inspected `wincred.go` precedent. Pin WinCred as the sole backend. Do not select DPAPI-encrypted files merely for parity: this repository inspection establishes a WinCred implementation, not a reviewed DPAPI identity design. Explicitly verify persistence mode, native missing/denied/locked error mapping, intended user/session access and .NET behavior before adopting the adapter; these properties are not proven by `cred.Write()` in the wrapper.

Credential Manager and a same-user DACL must not be advertised as a per-application sandbox. Malicious same-login software is outside the approved boundary; stronger per-application key isolation is not a prerequisite. Native user-scoped protection and pairing possession remain required.

Use a named pipe restricted to the intended user/session, remote-client rejection, server/client identity validation, first-instance/squatting defenses and explicit logon/interactive-session checks. SID alone does not identify the interactive session. Do not reuse `ListenPipe(endpoint, nil)` as production protection. Cross-integrity input, UAC secure desktop and other-session access fail explicitly; no elevation or secure-desktop workaround. Native Windows transport/security/signing acceptance is still missing.

### Go / .NET placement

The independent module now exists at `source/computeruse`; native adapters should follow that placement, with small component-owned credential interfaces and OS adapters, not imports of `source/server/internal/secrets`. Account/service encoding, credential versioning, missing/error semantics and registry rules must be language-neutral. Go can reuse the reviewed patched keyring approach subject to dependency placement review; do not copy an entire host dependency graph or silently omit its Darwin patch. .NET needs a reviewed native Keychain/Credential Manager adapter or narrowly scoped library; none was established by this inspection. Sharing semantics does not require sharing private keys or making the broker a credential-export service. The next fixture requires neither native adapter nor additional package.

## 5. Implemented prior slice: isolated onboarding contract/state fixture

**Already present:** `verification/computer-use-onboarding/` is an isolated Go standard-library-only fixture module (Go version matching the existing fixture), not a production broker/auth package. Its files:

- `go.mod`, `README.md`: local/offline test instructions, state-only limitations, no credential backend/network/desktop use.
- `model.go`: distinct identity, grant, OS readiness, broker incarnation and consent-transaction records; requested scopes represented explicitly, no shipping defaults.
- `ports.go`: injected `CredentialStore`, `EnrollmentRegistry`, `GrantLedger`, `ConsentDecisionSource`, `ReadinessProbe` and deterministic ID source. Consent inputs are explicitly **test assertions**, not evidence that IPC consent is trusted.
- `coordinator.go`: first-enable/reconnect/revoke/recover transitions with fail-closed partial commits; no signing/verification, IPC bootstrap, native stores, real permissions or production key generation.
- `coordinator_test.go`: table-driven tests below with in-memory stores and failure injection; synthetic credential handles only.

This slice deliberately tests state/UX invariants without selecting a production auth mechanism or embedding one in the transport fixture. Leave the proven transport fixture unchanged. No client model-tool registration, host fallback, source proto edits, packaging changes, native store reads or OS prompts.

Minimal tests:

1. One synthetic application consent decision authorizes the exact enrollment/grant transaction; no second enrollment prompt and no grant merely from enrollment. Denial leaves operations disabled. OS-required actions are reported separately, not counted as extra app consent or marked satisfied.
2. Reconstruct coordinator/broker with a new incarnation and the same durable enrollment: same client identity, no re-pair, fresh attachment, no old lease authority. The historical fixture tests two injected lifetime policies; it predates the now-approved durable lifetime and does not select current product policy.
3. Scope expansion, newly available backend capability, normal restart and reconnect cannot broaden a grant. Local grant revocation and enrollment revocation survive reconstruction and defeat stale attachments/pending consent; reconnect never regrants/re-enrolls.
4. Missing vs denied/locked/corrupt/unavailable credential states remain distinct; only explicit first-enable with genuinely absent identity may provision. Failed secret write, registry commit, grant commit and each crash point leave desktop operations denied and never report success. Recovery cannot override revocation or duplicate a consent decision.
5. Separate synthetic clients cannot substitute IDs/key references, read another client's grants/results, or claim remote executor/conversation authority. This is state-validation coverage, **not** cryptographic authentication or OS process-isolation proof.
6. No secret value appears in formatted status/errors/test logs; no file/plaintext fallback. All tests use memory fakes, no native credential access even when run on macOS/Windows.

Offline command (prior outcomes are recorded in the fixture README), from the fixture directory: `GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off go test ./... -race -count=1 -timeout=30s`, with fixture-local writable build cache. No dependency download or toolchain install. The fixture should have no native or network implementation to accidentally exercise. A subsequent separately reviewed production integration slice can wire a reviewed bootstrap and native adapters to the established local transports, then prove Go/.NET identity continuity using synthetic native-store accounts in separately authorized environments.

## 6. Decisions requiring approval/security resolution vs ordinary choices

### Resolved boundary, remaining policy decisions and implementation review

1. **Trust boundary resolved; bootstrap mechanics remain:** same-login processes are trusted; mandatory signed-client admission and same-user-malware isolation are not gates. Implement and review first-use broker/client pairing for both newly launched and already-running brokers using protected user/session endpoints and protected durable credentials. Tie the single application decision to the exact client/session/scope/transaction; do not accept an unbound `approved=true`, remote labels or “first caller wins” as desktop authorization. An inherited private launch channel is a possible implementation technique, not a complete shared-broker protocol or a new product-policy question.
2. **Grant scope/lifetime resolved; consent validation remains:** the approved one-prompt bundle is screen observation, clicking/background input, typing and bringing windows forward, persistent for that client on this computer until revoked. Clipboard and future scopes are excluded. OS/session readiness, a fresh validated authenticated current attachment, and separate operation approval remain mandatory. The production implementation must validate who shows/accepts the application decision and bind/deduplicate concurrent flows without allowing another client to approve itself. These mechanics do not block a pure evaluator of trusted snapshots; it must not claim to authenticate consent or attachment inputs.
3. **Credential scheme resolved; recovery/management remain open:** pinned mutual TLS with native Keychain/Windows Credential Manager storage is approved. P-256 remains a recommendation; TLS 1.3, fresh authentication and no resumption are approved, subject to the narrow handshake amendment above. Finalize native API/storage/signing behavior and certificate renewal through engineering/security review. Policy decisions remain for repair/reset/reinstall/lost keys/broker replacement, tombstone/rollback recovery and who may revoke/manage another client. Until resolved, changed/inconsistent state blocks; never regenerate identity on store errors or erase revocation as “repair.” No live native access or trials are authorized.
4. **Trusted remote binding:** the later executor adapter must supply verified authority with stale-generation/process rejection and operation approval. Local pairing alone cannot open this path. Shape/validation belongs with execution-location security review, not a caller-supplied metadata field in this slice.

### Ordinary implementation choices (no new threat-model approval needed)

Fixture file names/interfaces, table-driven tests, memory/failure fakes, explicit error categories, separate state records, staged commit/recovery mechanics, deterministic test IDs, secret-free diagnostics and offline execution are ordinary bounded engineering. They must preserve the approved invariants and must not choose policy defaults under the cover of a fixture. Isolated fixture development was already in scope per `foundation-verification.md`; no fresh authorization ceremony is needed merely to write such tests.

### Remaining design blockers versus native test gates

**Design/security blockers (not just missing tests):** exact macOS peer audit/interactive-session binding, Windows pipe/logon/desktop-token binding, protected endpoint paths/DACL/handle access, certificate profile and renewal, restricted bootstrap possession/consent concurrency, two-store reconciliation and dispatch fencing. Recovery/reset, cross-client management and rollback/tombstone retention remain actual policy decisions; no default is selected. `local-auth-direction.md` separates source-backed API candidates from unverified declarations.

**Later native test gates:** native Windows transport/ACL/session execution and signing; macOS shipped-path Keychain/TCC/signature behavior; .NET native secret adapters; two-client upgrade/repair/uninstall; Cua provenance and helper permissions; retention/recovery resource bounds; and security review remain gates. They require the appropriate reviewed implementation and authorized environments, not repeated approval of remembered pairing. Existing transport success proves none of them. No installation, live store access or desktop trial is authorized by this document.

## 7. Current bounded progress and next gate

The prior state fixture is present (`model.go`, `ports.go`, `coordinator.go`, `coordinator_test.go`); its synthetic identity checks are not signed-process isolation. The next implemented slice is `verification/computer-use-contract/`: a standard-library-only development fingerprint fixture with a precisely framed, language-neutral source-bundle encoding, shared golden vectors and independent Go/Python checks. This advances plan Phase 2's deterministic fingerprint requirement without inventing a broker API or production handshake. It leaves the transport and onboarding fixtures unchanged. Source-byte fingerprints deliberately reject comment/whitespace drift and are not semantic compatibility or authentication proofs.

Verified offline on 2026-11-27 with installed `go1.26.3 darwin/arm64`: `go test ./... -race -count=1 -timeout=30s` passed (`1.193s`); `go test ./... -cover -count=1 -timeout=30s` passed (`0.139s`, **100.0% statements**); `python3 -B -m unittest -v test_fingerprint.py` passed (**3 tests**). Commands ran from `verification/computer-use-contract/` with `GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOWORK=off` and fixture-local build/module/temp caches as documented in its README. These results verify only the source-fingerprint fixture, not generated Go/C# compatibility, production pairing, or platform acceptance.

This historical fingerprint slice introduced no production bootstrap, grant persistence implementation, retention policy, native store access, desktop activity, dependency install or network use. The next contract gate is wiring the fingerprint into component generation and a fake attachment compatibility handshake once the component schema exists, with explicit mismatch rejection and no active-broker replacement. That work need not wait for another same-login trust approval. Grant scope/lifetime are now explicitly approved as recorded above. Production consent-management/recovery authority and retention/resource bounds remain review gates; native platform verification and remote executor binding remain separate gates. Algorithm/API/library/layout choices and protocol review are engineering work, not an unresolved attacker model.


## 8. Approved-policy component slice (2026-11-27)

Implemented the independent `source/computeruse` Go module (`cercano/source/computeruse`, Go 1.26.0), following foundation placement. `authorization/policy.go` contains pure value types and an evaluator; `authorization/policy_test.go` tests the approved bundle and persistent client/installation grant. Consent, grant, durable revocation authority, current runtime, caller-validated authenticated attachment, OS/session readiness and separate operation approval remain distinct. Unknown scopes, missing/corrupt/denied/unavailable records, mismatched identities/decisions/generations and stale attachments fail closed. No stores, transport, desktop, crypto, fake coordinator infrastructure or host-tool registration were added. The earlier fixtures are unchanged.

The evaluator does **not** authenticate callers or validate UI decisions. It consumes trusted snapshots, including a caller assertion of current authenticated attachment membership. Grant persistence is represented by durable records independent of runtime/session, not implemented disk persistence: tests retain those records while requiring a fresh validated attachment after restart/session change. A generation change defeats stale grant/consent/attachment snapshots; actual durable writes, anti-rollback and authorization-to-dispatch synchronization remain integration responsibilities. Same-user trust never supplies missing consent. Partial scope results must not be treated as full compound-operation approval.

Exact offline commands, from `source/computeruse`:

```sh
mkdir -p .cache/go-build .cache/mod .cache/tmp
export GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOWORK=off
export GOCACHE="$PWD/.cache/go-build" GOMODCACHE="$PWD/.cache/mod"
export GOTMPDIR="$PWD/.cache/tmp"
go test ./... -race -count=1 -timeout=30s
go test ./... -cover -count=1 -timeout=30s
go vet ./...
```

Installed `go1.26.3 darwin/arm64`: race PASS (`1.271s`), coverage PASS (`0.211s`, **100.0% statements**), vet PASS without diagnostics. No network, installs, native access, OS permission changes or desktop actions; no commits. See `source/computeruse/README.md` for exact limits and scope semantics. `spec.md` and `plan.md` were not changed.

**Next integration gate:** reviewed trusted record loader and authenticated current-attachment adapter, validating consent provenance and client/installation/session binding, authoritative durable revocation generations, storage error semantics and atomic authorization-to-dispatch fencing. This gate must not accept arbitrary `validated=true` IPC assertions or claim pure evaluation authenticates anything. Native bootstrap/storage/transport/platform acceptance and later execution-location binding remain separate gates. No additional product policy blocked this bounded evaluator; consent-management/recovery and retention questions are not silently settled by it.


## 9. Current documentation-only Phase 1 slice (2026-11-27)

Historical record (subsequent TLS approvals and the 2026-11-29 amendment above supersede its TLS policy/ordering interpretation): recorded the user-approved pinned mTLS/native storage scheme without then approving P-256/TLS 1.3 or settling recovery, cross-client management or rollback. `local-auth-direction.md` specifies proposed protected discovery/startup, separate native session and TLS identity checks, server-before-client proof, enrolled registry checks, every-transport reconnect/attachment validation, closed bootstrap/store states, and Go/.NET integration paths. Repository and already-cached source evidence supports several API candidates; exact SDK declarations and native session binding remain explicitly unverified. Private software key blobs are native-protected at rest but loaded into process memory for signing; hardware nonexportability is not assumed.

Phase 1 local authentication remains **partial** until native adapter/API selection and the stated design blockers are resolved. Native trials are a later separately authorized gate, not performed or authorized here. This slice edits only this file and `local-auth-direction.md`; no spec/plan/source changes, tests, network, installs, native stores, OS changes, desktop actions, commit or push. Prior test results above are historical, not rerun.

## Development compatibility admission (2026-11-29)

The existing `source/computeruse/internal/broker` now enforces the approved
development stale-definition gate at every trusted `Core.Attach`: connection-bound
`DevelopmentIdentity` is required, the embedded expected source fingerprint is
computed/cached at construction using `identity.Expected`, and `identity.Validate`
rejects missing, unknown-format or mismatched metadata with static
`ErrIncompatible`. Build labels remain diagnostic/ignored. Rejection precedes
attachment allocation, capacity consumption and idle lifecycle updates, and leaves
other compatible clients and their status/payload usable; it never kills or
replaces a broker. Metadata is supplied by trusted composition after independent
authentication, not by authority snapshots or observation request labels.
The existing service resolver sanitizes incompatibility to gRPC FailedPrecondition
while preserving authentication/denial precedence on all five RPCs. Matching
fingerprints do not rescue denied authority. No wire authority fields or new
listener, enrollment, store or native implementation were added.

Targeted race/vet, the offline full verifier and the existing fake-authority
Go/.NET Unix service interop gate passed using pinned cached `common.py` tools.
No native TLS/store/desktop activity, installs or fetches were performed. This
is development source-staleness admission only, not semantic compatibility or
native/security completion; native/platform and production integration remain
separate acceptance gates.
