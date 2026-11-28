# Local computer-use onboarding clarification and next slice

2026-11-27. **Clarification recorded; implementation proposal, not approved production authentication policy.** This supplements the existing effort without editing `spec.md` or `plan.md`. Read alongside `foundation-verification.md`: its parent verification supersedes the older foundation inventory's transport/tooling status. This task inspected source only; no builds, tests, installs, network requests, desktop actions, settings changes or Git operations were performed.

## 1. User direction now recorded

- **Approved:** remember local client pairing across broker restart. An ordinary restart must not require pairing again. Durable client identity is distinct from a connection, broker process incarnation, interactive desktop session and an operation ID.
- **Required experience:** enabling computer use is **one clear application prompt and go**, not separate user-facing enrollment and desktop-grant ceremonies. CLI and a future desktop UI use the same underlying semantics. Automatic local provisioning replaces manual credential copying, token pasting, editing config, or configuring Cua/MCP.
- **Separate internally:** enrollment authenticates a local client; a desktop grant authorizes explicitly disclosed operations. One UI confirmation may initiate both transactions, but enrollment alone, same-user locality, a workspace permission, or existing W/X modes must never imply a desktop grant.
- **OS requirements still apply:** the application cannot bypass macOS Accessibility/Screen Recording, Keychain authorization/unlock, or Windows session/privilege/security restrictions. Explain required OS steps in the same onboarding flow, report readiness honestly, and resume after they are satisfied. “One application prompt” is not a promise of one total OS interaction or working control before required grants exist.
- **No silent broadening or regrant:** pairing/reconnect/restart/update must not add capabilities, reset denial/revocation, or silently re-enroll a revoked identity. Explicitly enabling again can initiate a fresh, clearly scoped user decision; merely reconnecting cannot. OS revocation must not trigger an automatic grant loop.
- **Remote authority remains separate:** remembered local credentials do not enroll an executor with a host, authorize a conversation, provide operation approval, or validate caller-supplied remote labels. Later routing remains owned by `efforts/client-side-tool-execution` and uses its authenticated selected-executor channel only.

This approval resolves persistence of **pairing**, not grant duration, grant persistence across restarts, eligibility of arbitrary same-user programs, signer allowlists, key format, recovery policy, or trust bootstrap. Do not infer those approvals from the desired low-friction UX.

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

1. Discover or launch the installed broker in the current OS user's interactive desktop session. Check endpoint ownership and expected server identity before submitting any enrollment material. A launcher is not privileged and does not own the broker's lifetime. No TCP fallback, administrator service, second remote listener, or killing an incompatible active broker.
2. Read non-secret identity metadata first. Existing usable pairing takes the reconnect path. A missing, locked, denied, corrupt, incompatible or revoked record has a distinct outcome; errors never silently cause a new identity. Do not open/read every secret merely to render status.
3. On explicit first enable, show one application confirmation identifying the local client, selected desktop, exact requested capability set, what observation/input/foreground control means, stop/revoke controls, and applicable vision-processing destination. Wording must not imply local-only inference. Enrollment is automatic plumbing, not a second “pair this client?” dialog. Exact scope defaults remain a policy decision (section 6).
4. Generate/provision credentials locally using a reviewed authenticated bootstrap, then commit the enrollment and separately scoped desktop grant authorized by that confirmation. No credentials in terminal output, clipboard, command line, URLs, environment, ordinary configuration or diagnostic logs. No application prompt may be accepted just because an arbitrary IPC caller says the user clicked Yes.
5. Use a recoverable staged transaction: enrollment may become durable before grants, but desktop operations stay disabled until the grant commit is durable and authorization is checked. Store failure cannot acknowledge successful onboarding. After crash/failure, reconciliation may finish already-authorized bookkeeping for the exact pending transaction, never mint a new grant decision. Revocation/generation change wins over pending work.
6. Check OS readiness separately; show the OS-required action and blocked state, not fabricated success. Grant only the intersection of local policy, requested/approved scope, current desktop/session, operation approval where required, and currently available OS capabilities. A new feature or OS grant becoming available is not permission to expand that intersection.
7. Reconnect with the existing pairing after broker restart. Establish a fresh connection/session/incarnation and discard stale leases/attachments; pairing is not a retained control lease. Resolve interrupted operations through records, never replay input. Reuse desktop authorization only under an explicitly approved persistence rule; this document does not settle that rule.

Suggested state separation (names illustrative): `Identity = absent / usable / unavailable / revoked`; `DesktopAuthorization = none / scoped / denied / revoked`; `OSReadiness = ready / needs-user-action / unsupported`; `Attachment = disconnected / current`. “Paired” must not collapse these into `enabled=true`.

## 4. Concrete credential and identity candidate for security review

### Shared model

Prefer **per-client proof-of-possession key pairs**, with broker trust pinned separately, rather than one shared bearer token that every CLI/.NET client can read. This is a proposal, not a selected cryptographic protocol. Production algorithm, challenge protocol, channel binding and key rotation need review; do not invent a custom production handshake in the next slice.

- A durable random broker installation identity and trust key persist across broker process restarts. A fresh unpredictable broker incarnation and attachment identity distinguish each runtime. Endpoint paths and process IDs are discovery hints, not identities or trust roots.
- Each local client installation/profile has its own random client ID and credential generation/key reference. CLI, .NET harness and future desktop app do not share a global client secret. Display names, executable paths and bundle IDs are labels until independently verified. Reinstall/profile reset is not automatically the old client.
- Broker enrollment registry stores the client's public key, verified application provenance (if supported by the approved threat model), status/revocation generation and enrollment transaction ID. Client metadata stores expected broker identity/public key and its own non-secret key reference. Private keys remain in native secret stores; never place host/executor/model credentials there.
- Fresh mutual possession proof must bind the negotiated contract, both peers, user/desktop context and connection/incarnation, and reject replay/substitution. A pinned broker key does **not** solve first-use trust; bootstrap is still a blocking security decision.
- Keep an explicit scoped grant ledger separate from enrollment. A grant references client identity/generation, scope, desktop/session constraints, consent decision and revocation generation. Restoring an enrollment record cannot reconstruct a deleted grant. Missing/corrupt authorization state fails closed; no “default allow” repair. Retain revocation information across ordinary restarts; rollback/reset recovery policy still needs review.
- Store non-secret registry/metadata under a dedicated per-user component state directory, separate from the ephemeral per-desktop endpoint. Use transactional replacement/locking, validated ownership, and no symlink-following shortcuts on macOS; explicit user-restricted ACLs on Windows (Unix mode bits are not a Windows ACL). Consistency between native secrets and metadata requires recovery tests; atomic rename alone is not a two-store transaction or anti-rollback protection.

### macOS candidate

Use login Keychain generic-password items under a new dedicated service namespace (illustrative: `cercano-computer-use`; not a release identifier). Accounts distinguish broker trust key and each client/profile key. Allow **only** the Keychain backend, disable synchronization explicitly, and propose unlocked-only accessibility pending lifecycle review. A locked/denied/unavailable Keychain produces an actionable blocked state, never a file-store fallback or silent key replacement.

Prefer each executable owning its own secret, with only public verification material exchanged; do not broaden Keychain access so unrelated clients can read a shared master credential. Follow the existing stable signing-identifier convention, but review actual designated requirements/ACL construction for shipped CLI, broker and desktop binaries. The repository's `KeychainTrustApplication: true` alone is insufficient evidence. The helper should not receive client pairing keys. Signed broker/helper launch-path Accessibility and Screen Recording attribution remains a separate gate from Keychain access.

For transport, use a validated owner-only runtime directory and socket, verify peer user/session, defend against stale socket replacement and symlink attacks, and authenticate the broker rather than trusting its pathname. Same UID authenticates an OS principal, not an approved app. Whether macOS audit-token/code-signature verification provides the required app boundary must be decided and proven; a claimed bundle ID or PID is not sufficient.

### Windows candidate

Use **user-scoped Windows Credential Manager generic credentials** with a dedicated prefix/service and per-broker/per-client accounts, following the inspected `wincred.go` precedent. Pin WinCred as the sole backend. Do not select DPAPI-encrypted files merely for parity: this repository inspection establishes a WinCred implementation, not a reviewed DPAPI identity design. Explicitly verify persistence mode, native missing/denied/locked error mapping, intended user/session access and .NET behavior before adopting the adapter; these properties are not proven by `cred.Write()` in the wrapper.

Credential Manager and a same-user DACL must not be advertised as a per-application sandbox. If defending against malicious same-user software requires stronger key isolation, return for architecture review rather than pretending the store supplies it.

Use a named pipe restricted to the intended user/session, remote-client rejection, server/client identity validation, first-instance/squatting defenses and explicit logon/interactive-session checks. SID alone does not identify the interactive session. Do not reuse `ListenPipe(endpoint, nil)` as production protection. Cross-integrity input, UAC secure desktop and other-session access fail explicitly; no elevation or secure-desktop workaround. Native Windows transport/security/signing acceptance is still missing.

### Go / .NET placement

The future independent module can follow `foundation.md`'s `source/computeruse` proposal, with small component-owned credential interfaces and OS adapters, not imports of `source/server/internal/secrets`. Account/service encoding, credential versioning, missing/error semantics and registry rules must be language-neutral. Go can reuse the reviewed patched keyring approach subject to dependency placement review; do not copy an entire host dependency graph or silently omit its Darwin patch. .NET needs a reviewed native Keychain/Credential Manager adapter or narrowly scoped library; none was established by this inspection. Sharing semantics does not require sharing private keys or making the broker a credential-export service. The next fixture requires neither native adapter nor additional package.

## 5. Exact next coding slice: isolated onboarding contract/state fixture

**Next:** create `verification/computer-use-onboarding/`, an isolated Go standard-library-only fixture module (Go version matching the existing fixture), not a production broker/auth package. Proposed files:

- `go.mod`, `README.md`: local/offline test instructions, state-only limitations, no credential backend/network/desktop use.
- `model.go`: distinct identity, grant, OS readiness, broker incarnation and consent-transaction records; requested scopes represented explicitly, no shipping defaults.
- `ports.go`: injected `CredentialStore`, `EnrollmentRegistry`, `GrantLedger`, `ConsentDecisionSource`, `ReadinessProbe` and deterministic ID source. Consent inputs are explicitly **test assertions**, not evidence that IPC consent is trusted.
- `coordinator.go`: first-enable/reconnect/revoke/recover transitions with fail-closed partial commits; no signing/verification, IPC bootstrap, native stores, real permissions or production key generation.
- `coordinator_test.go`: table-driven tests below with in-memory stores and failure injection; synthetic credential handles only.

This slice deliberately tests state/UX invariants without selecting a production auth mechanism or embedding one in the transport fixture. Leave the proven transport fixture unchanged. No client model-tool registration, host fallback, source proto edits, packaging changes, native store reads or OS prompts.

Minimal tests:

1. One synthetic application consent decision authorizes the exact enrollment/grant transaction; no second enrollment prompt and no grant merely from enrollment. Denial leaves operations disabled. OS-required actions are reported separately, not counted as extra app consent or marked satisfied.
2. Reconstruct coordinator/broker with a new incarnation and the same durable enrollment: same client identity, no re-pair, fresh attachment, no old lease authority. Test both proposed grant-lifetime behaviors via an explicit injected test policy; neither becomes a production default.
3. Scope expansion, newly available backend capability, normal restart and reconnect cannot broaden a grant. Local grant revocation and enrollment revocation survive reconstruction and defeat stale attachments/pending consent; reconnect never regrants/re-enrolls.
4. Missing vs denied/locked/corrupt/unavailable credential states remain distinct; only explicit first-enable with genuinely absent identity may provision. Failed secret write, registry commit, grant commit and each crash point leave desktop operations denied and never report success. Recovery cannot override revocation or duplicate a consent decision.
5. Separate synthetic clients cannot substitute IDs/key references, read another client's grants/results, or claim remote executor/conversation authority. This is state-validation coverage, **not** cryptographic authentication or OS process-isolation proof.
6. No secret value appears in formatted status/errors/test logs; no file/plaintext fallback. All tests use memory fakes, no native credential access even when run on macOS/Windows.

Proposed command after creation (not run here), from the fixture directory: `GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off go test ./... -race -count=1 -timeout=30s`, with fixture-local writable build cache. No dependency download or toolchain install. The fixture should have no native or network implementation to accidentally exercise. Subsequent slice, **after security choices below are settled**, can wire an approved bootstrap and native adapters to the established local transports, then prove Go/.NET identity continuity using synthetic native-store accounts in separately authorized environments.

## 6. Decisions requiring approval/security resolution vs ordinary choices

### Material decisions still requiring review (do not silently implement)

1. **Enrollment/bootstrap trust and attacker model:** are other same-user processes outside the protected boundary, or must the broker admit only verified signed clients? How does the single app confirmation reach the broker authentically, including when another client already launched it? How does a client authenticate the broker on first use? An inherited private bootstrap channel to an owned child may help first launch, but is not by itself a shared-broker or same-user-malware solution. Reject “first caller wins,” TOFU without reviewed threat model, self-declared labels, or arbitrary UI-supplied `approved=true`.
2. **Grant scope/lifetime and consent owner:** what precisely does Enable authorize (screen, background input, foreground, future clipboard), at what client/session scope, and does any grant survive process restart/logout? Remembered pairing is approved; remembered desktop grants and blanket all-capability consent are not. Decide who may show/accept the application decision and how concurrent CLI/desktop flows deduplicate it without letting another client approve itself. Persistent scoped grants could deliver the desired restart experience, but are only a candidate until approved. A narrower policy must still preserve the one-prompt first-enable flow.
3. **Credential scheme and recovery:** approve/reject the proof-of-possession candidate versus a reviewed alternative, native store access/signing rules, trust/key rotation, pairing lifetime and repair/reset/reinstall behavior. Define tombstone/rollback recovery and who can revoke/manage other clients. Never auto-accept a changed broker key, regenerate identity on store errors, or erase revocation as “repair.”
4. **Trusted remote binding:** the later executor adapter must supply verified authority with stale-generation/process rejection and operation approval. Local pairing alone cannot open this path. Shape/validation belongs with execution-location security review, not a caller-supplied metadata field in this slice.

### Ordinary implementation choices (no new architecture approval needed)

Fixture file names/interfaces, table-driven tests, memory/failure fakes, explicit error categories, separate state records, staged commit/recovery mechanics, deterministic test IDs, secret-free diagnostics and offline execution are ordinary bounded engineering. They must preserve the approved invariants and must not choose policy defaults under the cover of a fixture. Isolated fixture development was already in scope per `foundation-verification.md`; no fresh authorization ceremony is needed merely to write such tests.

### Evidence/access blockers, not unresolved product policy

Native Windows transport/ACL/session execution and signing; macOS shipped-path Keychain/TCC/signature behavior; .NET native secret adapters; two-client upgrade/repair/uninstall; Cua provenance and helper permissions; retention/recovery resource bounds; and security review remain gates. They require the appropriate reviewed implementation and authorized environments, not repeated approval of remembered pairing. Existing transport success proves none of them. No installation, live store access or desktop trial is authorized by this document.
