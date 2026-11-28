# Local authentication direction — review candidate

2026-11-27. This is a source-informed proposal for the next Phase 1 task, **not approved production security policy or implemented authentication**. Read `onboarding.md` for settled user decisions. No native-store access, OS changes, endpoint creation or desktop actions were performed for this proposal.

## Settled boundaries

Same-login processes are trusted; other users/sessions and remote callers are not. Pairing persists. One Enable prompt authorizes the four approved capabilities for this client on this computer until revoked. Enrollment, desktop grant, OS readiness and operation approval remain distinct. No second remote listener or host-local fallback. Do not reopen these decisions.

## Proposed implementation

- Protected Unix sockets on macOS and named pipes on Windows, partitioned by native user and interactive session. No TCP fallback. Peer user/session validation is mandatory, not a caller-provided ID.
- Standard TLS 1.3 over the local stream, pinned broker public key, per-client ECDSA P-256 key and mutual authentication for enrolled clients. Use standard Go/.NET TLS implementations rather than a custom signing challenge protocol. Initially disable resumption; each new transport requires authentication and a fresh attachment.
- Durable broker installation identity per OS user, separate from broker session/incarnation; durable client identity per installation/profile. Private keys remain in dedicated macOS Keychain / Windows Credential Manager namespaces, never logs, arguments, environment, config or a plaintext fallback.
- Bootstrap a broker public-key pin only from validated owner-protected local metadata under the approved same-login boundary. Changed pin or inconsistent metadata/secret state fails closed. Native endpoint and metadata protection must be verified before relying on this bootstrap.
- First enrollment uses server-authenticated TLS, native peer checks and client key possession. Pre-enrollment methods are limited to bounded onboarding, not desktop operations. The exact displayed consent transaction binds client, installation, session, incarnation, four-scope bundle and current generations. The designated authenticated transaction connection alone can submit that decision; no unbound `approved=true` RPC.
- Keep separate durable enrollment, consent and grant records. Interrupted commit stays disabled; recovery may finish only the exact already-authorized transaction, with revocation winning. Attachments and dispatch must revalidate current authority and serialize against revoke/detach/readiness changes.

## Real credential alternatives

| Axis | Pinned mutual TLS — recommended | Pinned server TLS plus per-client bearer secret |
|---|---|---|
| Client proof | Standard TLS key possession; private key not sent | Random secret sent only after server authentication |
| Go/.NET implementation | Certificate/key adapters plus TLS hooks | Simpler token metadata and native secret adapters |
| Exposure | Avoids application-layer reusable secret transmission | Must prevent token leakage in metadata/diagnostics |
| Revocation | Registry check in addition to certificate validation | Registry/token invalidation; active attachments still fenced |
| Common requirement | Protected bootstrap, native stores, session checks, exact consent | Same |

Neither choice establishes trust in local metadata or grants desktop consent by itself. Mutual TLS is recommended for its standard possession proof and reduced application-token handling, at the cost of certificate integration. The bearer alternative is viable within the approved threat model but needs more careful application-layer secret handling.

## Unresolved policy gates

`onboarding.md` section 6 explicitly reserves credential-scheme approval, recovery/reset policy and management authority. Before production wiring, resolve:

1. Credential scheme above.
2. Who may revoke/manage another local client's grants: self-only management versus a designated local management surface.
3. Lost keys, reinstall and broker identity replacement: explicit reset requiring fresh Enable versus a separately authenticated recovery path preserving grants. Until resolved, these conditions remain errors; no repair/reset operation should be implemented.
4. Restored-state/rollback handling and tombstone retention. Atomic rename is not anti-rollback or a transaction across native secrets and metadata.

These questions do not prevent non-authorizing generation tests. Do not implement policy defaults under the guise of a fake or silently erase revocations.

## Source precedents and remaining verification

- `source/server/internal/modelhost/ensure.go`: server verification precedes token-bearing calls; redial cannot bypass verification. Reuse the invariant, not its TCP/custom HMAC mechanics.
- `source/server/internal/modelhost/runperm_unix.go`: Unix ownership/path checks. Its non-Unix sibling skips equivalent protection and is not a Windows solution.
- `source/server/internal/filelock/`: advisory locking only; secure the path separately.
- `source/server/third_party/keyring/`: native backend APIs and Darwin error preservation. Windows enumeration suppresses errors and must not decide identity absence.
- `verification/computer-use-transport/local/local_windows.go`: test-only default pipe configuration, not a production access-control list.

Exact macOS audit/session APIs and Windows logon-session pipe security need platform adapter review and native tests. Windows must reject remote pipe clients and endpoint squatting; user SID alone is insufficient. Go/.NET Keychain/WinCred access, shipped signing continuity, lock/session transitions and other-user/session refusal remain unproven. No production adapter is introduced by this document.
