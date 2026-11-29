# macOS .NET TLS interoperability gate — 2026-11-29

Status: runtime acceptance remains unproven; the pre-disclosure blocker interpretation below is superseded by the user-approved 2026-11-29 narrow amendment. No implementation, native TLS trial, credential access, desktop action, runtime switch or dependency installation was performed for this investigation. The later policy amendment is documentation-only.

## Historical source evidence (preserved)

Delegated investigation reported the configured SDK 10.0.401, runtime Microsoft.NETCore.App 10.0.12 (commit 95017c711e), osx-arm64. Inspected official runtime source tag `v10.0.12`, not Linux/OpenSSL behavior. The existing ServiceInterop fixture uses plaintext HTTP/2 over Unix sockets and fake attachment resolvers; its successful gate is not mutual TLS acceptance.

Source base: https://github.com/dotnet/runtime/blob/v10.0.12/

- `src/libraries/System.Net.Security/src/System/Net/Security/Pal.OSX/SafeDeleteSslContext.cs:344–364`: default SecureTransport protocol support list ends at TLS 1.2; explicit protocol settings are checked against that list.
- `src/libraries/System.Net.Security/src/System/Net/Security/Pal.OSX/SafeDeleteNwContext.cs:34–38,115` and `SslStreamPal.OSX.cs:443–451` in the parent Security directory: an opt-in Network.framework client backend exists, controlled by `System.Net.Security.UseNetworkFramework` / `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK`. Therefore a blanket claim that .NET 10 has no macOS TLS 1.3 implementation would be incorrect.
- `src/libraries/System.Net.Security/src/System/Net/Security/SslStream.IO.cs:299–320`: Network.framework path acquires client credentials before native handshake, awaits native handshake completion, then performs managed completion/validation. `SslStream.Protocol.cs:347–351,576–580` connects credential acquisition to certificate selection.
- `src/native/libs/System.Security.Cryptography.Native.Apple/pal_networkframework.m:253–290`: challenge callback supplies client identity to native TLS; verification callback records the server chain and unconditionally calls `complete(true)`, explicitly deferring validation. Parent independently fetched this exact source and confirmed these branches and comments. This is not a pre-disclosure managed pin-validation gate.

Installed reference XML reported by the investigator exposes `EnabledSslProtocols`, `ApplicationProtocols`, `AllowTlsResume`, `LocalCertificateSelectionCallback`, and `RemoteCertificateValidationCallback`. Existence of settings does not prove backend enforcement. In particular, no-resumption compliance on the opt-in backend was not established.

## Current policy and interpretation (2026-11-29)

The user expressly permits public client certificate disclosure during the TLS
handshake. The protected broker SPKI pin and cryptographic server proof must
validate **before any application traffic**, including the HTTP/2 preface and
RPCs. Private keys stay private; server-side client authentication, current
enrollment checks and separate desktop authorization are unchanged. TLS 1.3,
fresh authentication on every connection, no resumption and no early application
data remain required. See `local-auth-direction.md` for the authoritative amendment.

The earlier interpretation required protected pin/server-proof validation before
client identity disclosure and treated the inspected backend's lack of a
pre-disclosure managed validation gate as a blocker. That interpretation is now
superseded, not the source findings above. Certificate selection, native identity
handoff, wire disclosure and cryptographic server-proof verification remain
distinct events; no wire-disclosure attack or Apple internal message ordering was
established. The reported native `complete(true)` behavior is historical evidence,
not authorization to add blanket validation bypass.

Neither .NET 10 nor .NET 11 runtime acceptance is proven. The amended policy alone
does not establish that pin and cryptographic server-proof validation precede
application traffic, nor that TLS 1.3, fresh authentication and no resumption are
enforced. Go transport credentials and plaintext Go/.NET lifecycle interoperability
remain independent evidence, not macOS .NET mutual TLS acceptance.

## Remaining review boundary

Source investigation is a separate task; this amendment adds no source findings
or runtime results. A reviewed path must still establish the application-traffic
gate and every unchanged requirement before acceptance. No alternative backend,
native library, helper boundary or runtime patch is selected. No blanket bypass
validation, system-root fallback, plaintext fallback, TLS downgrade, private-key
sharing, installation or live trial is authorized by this amendment. Bounded
offline implementation/testing remains governed by the existing run; no runtime
switch or production integration is enabled here. The local two-consumer milestone
remains incomplete; Windows remains deferred under macOS-first sequencing.

## Follow-up source investigation under amended policy

Read-only investigation of official runtime tags `v10.0.12` and `v11.0.0` reports:

- `SslStream.IO.cs:299–319,582–639` (10) and `:307–320,621–698` (11): native handshake completion is followed by managed certificate validation; `_handshakeCompleted` is set only on success. Ordinary managed writes require authenticated state. Callback rejection fails authentication; callback exceptions also fail rather than authorize traffic.
- `System.Net.Http/.../SocketsHttpHandler/ConnectionPool/HttpConnectionPool.cs:613–628,657–671` (10), `:639–654,683–697` (11), and `ConnectHelper.cs:58–109`: HTTPS over a raw stream from ConnectCallback awaits TLS authentication before returning the connection. Returning a prebuilt SslStream instead changes responsibilities and should not be assumed to receive handler validation again.
- `HttpConnectionPool.Http2.cs:185–253` (10), `:194–262` (11), and `Http2Connection.cs:197–208` (10), `:200–211` (11): normal HTTP/2 setup/preface follows that awaited authentication. Trusted callbacks must not independently write application bytes.
- `Pal.OSX/SafeDeleteNwContext.cs:381–420` (10), `:386–432` (11): the inspected native setup does not pass `AllowTlsResume`. This means the client setting alone is not demonstrated enforcement, not that resumption has been observed. Whether the existing ticket-disabled, resumed-state-rejecting Go broker provides sufficient fresh-authentication enforcement for accepted paired connections is a separate follow-up.

These source findings support the managed application-data gate; they are not runtime acceptance or proof of all Apple-internal buffering behavior. Proposed verification is a synthetic TLS server counting decrypted application bytes while a bounded client pin callback is held, rejected, throws, or succeeds. Rejection must yield zero HTTP/2 preface/RPC bytes; acceptance must permit progress only after validation. No such test was executed during this investigation.

### Paired-broker fresh-authentication enforcement

Follow-up inspected the configured Go 1.26.3 runtime and `localauth/handshake.go`.
`baseTLS` sets TLS 1.3 only and `SessionTicketsDisabled: true`; `ServerHandshake`
also rejects `DidResume`, checks current enrollment and validates the client
profile/pin. In Go `crypto/tls/handshake_server_tls13.go:292–298`, disabled tickets
cause return from resumption checking before ticket unwrap or PSK selection.
The parent independently read this early return and the component configuration.
The investigation additionally traced fresh client CertificateVerify/Finished
verification before successful handshake return and disabled ticket issuance.
Thus the paired broker enforces fresh authentication of accepted connections;
this is not merely a claim that no new tickets are issued. Even assuming native
client caching of a rogue or old ticket, this broker cannot accept it as resumed
authentication while those settings remain in force. This closes the source-level
paired-broker resumption question without relaxing policy or claiming universal
client-side resumption suppression against arbitrary servers. Per-RPC enrollment
and revocation fencing remain separate responsibilities.

The configured absolute `/opt/homebrew/bin/dotnet` was reported by the follow-up
to provide SDK 10.0.401/runtime 10.0.12. An earlier PATH-only probe reported a
different installation (10.0.203/10.0.7) and does not establish a tooling blocker
for the existing absolute-path fixture. No installation or runtime change was made.
Native .NET interoperability and application-data boundary tests remain unrun;
fixture preparation must not be reported as runtime acceptance.

