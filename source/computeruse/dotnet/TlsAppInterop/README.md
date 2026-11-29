# Prepared TLS application-data fixture — no native acceptance

Independent of `ServiceInterop`; no production authentication, endpoint ownership,
protected enrollment, desktop authorization, or RPC lifecycle acceptance is claimed.

## Offline checks (default)

From the repository root:

```sh
python3 -B source/computeruse/scripts/verify_tls_app_interop.py
python3 -B source/computeruse/scripts/verify.py
```

The first command uses `common.py` absolute tool pins/cache, disables Go downloads,
performs locked NuGet restore (this project has no package dependencies), builds
both fixtures, and runs Go identity/fake-reader tests, .NET fake callback/coverage
tests, and Python mocked process-ownership tests. It does not execute TLS,
listeners, certificate stores, desktop code, or the runtime switch. Diagnostics,
minidumps and core dumps are disabled where supported. The second command is the
existing offline layout/generation/build/unit/race verifier, not native interop.

## Observation contract

Explicit handshake completion and read-attempt fields distinguish coverage from
an all-zero failed-handshake result. While the managed callback is held, the Go
server must finish a real decrypted read with a 250 ms deadline before reporting
the held observation. Only a temporary timeout with zero bytes meets that gate;
missing handshake/read, premature bytes and deadline failures fail closed. The
controller releases the callback only after this observation. This is **empirical
bounded observation, not a mathematical proof about all timing schedules**.

Pinned Go 1.26.3 `crypto/tls/conn.go` `readRecordOrCCS` returns temporary network
errors without latching `c.in.err`; partial input remains in `rawInput`.
`SetReadDeadline` forwards to the underlying connection. Thus this fixture resets
the deadline after a temporary read timeout before continuing the same read
stream; non-temporary errors and deadline-reset failures cannot pass. The TLS
write-timeout corruption warning is not used as a read-resumption guarantee.

After rejection/throw, suppression requires the callback to have been reached,
a completed handshake, an attempted read, zero cumulative decrypted bytes, and
an actual terminal EOF or remote TLS alert. Timeout, generic read failure and
unobserved states are not suppression evidence. Unknown-client rejection is
separate admission-refusal evidence, not a data-suppression claim.

The positive path stops after the 24-byte HTTP/2 client preface. There is no
HTTP/2 response or RPC parser/service: **this is not an RPC test**. New handlers
and connections refuse transparent retries; Go rejects resumption and performs
fresh enrollment lookup. Default `DidResume` on failed handshakes proves nothing.

## Native path remains blocked, not approved

Do not execute `--native-approved` during preparation. It would set
`DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK=1` only for the newly spawned
fixture, not the parent, runtimeconfig or global configuration. The native method
currently refuses even with that flag; it cannot yet run this experiment.

Parent source inspection of the configured .NET runtime tag v10.0.12
[`AppleCertificatePal.Keys.macOS.cs`](https://github.com/dotnet/runtime/blob/v10.0.12/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/AppleCertificatePal.Keys.macOS.cs)
confirms `CopyWithPrivateKey` calls `CreateTemporaryKeychain` when the supplied
key has no Keychain, then binds a certificate/private-key identity through native
APIs. Calling `CreateSelfSigned` is therefore **not verified store-free**, even
without explicitly opening an X509Store or exporting a private key in fixture
code. The macOS native method fails before key creation, child start, socket
creation or TLS. A store-free identity strategy is not mandatory: a normal
disposable runtime Keychain could instead be explicitly authorized after reviewing
creation, private-key handling, disposal and possible crash residue. Neither the
TLS policy amendment nor the existing opt-in flag authorizes that store access.
The refusal gate needs a reviewed change after the chosen scope is approved.
Offline fake checks do not execute these APIs or establish native callback
ordering, Keychain cleanup or interoperability.

For a future native implementation the parent registers Darwin kqueue exit
observation while the session leader is still unreaped, signals its owned group
before the sole wait, and never signals after reap. An inherited Go witness pipe
provides nested-child evidence without process enumeration. Setup, timeout,
interrupted wait, kill or witness failure attempts bounded cleanup and reports
residual status unknown, never PASS. .NET cleanup does not query `child.Id` after
Start failure, preserves the temporary directory when status is unknown, and
uses static errors. Forced termination may leave temporary socket directories.

No offline PASS establishes native certificate handling, possession proof,
application-data suppression, RPC acceptance or production authorization.
