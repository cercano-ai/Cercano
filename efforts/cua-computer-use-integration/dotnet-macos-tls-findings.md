# macOS .NET TLS interoperability gate — 2026-11-29

Status: blocked on a reviewed transport implementation direction, not permission to downgrade security. No implementation, native TLS trial, credential access, desktop action, runtime switch, dependency installation or policy change was performed for this investigation.

## Evidence

Delegated investigation reported the configured SDK 10.0.401, runtime Microsoft.NETCore.App 10.0.12 (commit 95017c711e), osx-arm64. Inspected official runtime source tag `v10.0.12`, not Linux/OpenSSL behavior. The existing ServiceInterop fixture uses plaintext HTTP/2 over Unix sockets and fake attachment resolvers; its successful gate is not mutual TLS acceptance.

Source base: https://github.com/dotnet/runtime/blob/v10.0.12/

- `src/libraries/System.Net.Security/src/System/Net/Security/Pal.OSX/SafeDeleteSslContext.cs:344–364`: default SecureTransport protocol support list ends at TLS 1.2; explicit protocol settings are checked against that list.
- `src/libraries/System.Net.Security/src/System/Net/Security/Pal.OSX/SafeDeleteNwContext.cs:34–38,115` and `SslStreamPal.OSX.cs:443–451` in the parent Security directory: an opt-in Network.framework client backend exists, controlled by `System.Net.Security.UseNetworkFramework` / `DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK`. Therefore a blanket claim that .NET 10 has no macOS TLS 1.3 implementation would be incorrect.
- `src/libraries/System.Net.Security/src/System/Net/Security/SslStream.IO.cs:299–320`: Network.framework path acquires client credentials before native handshake, awaits native handshake completion, then performs managed completion/validation. `SslStream.Protocol.cs:347–351,576–580` connects credential acquisition to certificate selection.
- `src/native/libs/System.Security.Cryptography.Native.Apple/pal_networkframework.m:253–290`: challenge callback supplies client identity to native TLS; verification callback records the server chain and unconditionally calls `complete(true)`, explicitly deferring validation. Parent independently fetched this exact source and confirmed these branches and comments. This is not a pre-disclosure managed pin-validation gate.

Installed reference XML reported by the investigator exposes `EnabledSslProtocols`, `ApplicationProtocols`, `AllowTlsResume`, `LocalCertificateSelectionCallback`, and `RemoteCertificateValidationCallback`. Existence of settings does not prove backend enforcement. In particular, no-resumption compliance on the opt-in backend was not established.

## Interpretation and limits

The approved component policy requires TLS 1.3, fresh authentication, and checking the protected broker pin and server proof before client identity disclosure. Local certificate selection, passing an identity into native TLS, actual wire disclosure, and verification of server CertificateVerify/Finished are distinct events. No wire-disclosure attack was executed here, and Apple's internal message ordering was not established. The inspected backend nevertheless does not gate native continuation/client identity on successful managed pin validation. Do not enable it as an assumed fix.

Go transport credentials and plaintext Go/.NET lifecycle interoperability remain useful independent components. Neither establishes the required macOS .NET TLS path. Do not add plaintext fallback, downgrade TLS, change trust to system roots/names, share private keys with another process, or interpret delayed rejection as pre-disclosure authentication.

## Next decision

Recommend a bounded design/feasibility review of an alternative macOS TLS transport implementation that preserves the existing policy and separate credential ownership. No new backend, native library, helper ownership boundary or runtime patch is selected by this note. An alternative is to defer authenticated macOS .NET support until a suitable runtime implementation is available; that leaves the local two-consumer milestone incomplete. Both require explicit direction before changing the approved architecture or completion scope. Windows remains deferred under macOS-first sequencing, not a workaround for this macOS gate.
