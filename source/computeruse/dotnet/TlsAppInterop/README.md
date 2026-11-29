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

## Bounded native trial — failed on 2026-11-29

One authorized `--native-approved` invocation exited 1 after a .NET
`SafeDeleteNwContext` receive-callback crash at the first accepted-connection case.
The parent confirmed process cleanup but found remaining filesystem entries and
retained the private run directory. No retry or residual deletion was performed.
See `efforts/cua-computer-use-integration/tls-native-trial.md` at the worktree root
for exact recovery metadata and limits. Native acceptance remains incomplete.

Permission covered a bounded synthetic trial with runtime temporary Keychains,
subject to these protections. Preparation and the default verifier **do not run
native TLS**. Any further native run requires renewed authorization; the
NetworkFramework switch is set only in the child's environment, never globally.
The fixture pins Microsoft.NETCore.App **10.0.12**, disables roll-forward, and
checks the runtime version before key creation. Missing runtime means failure;
this preparation installs nothing.

Reviewed runtime v10.0.12
[`AppleCertificatePal.Keys.macOS.cs`](https://github.com/dotnet/runtime/blob/v10.0.12/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/AppleCertificatePal.Keys.macOS.cs)
can create a temporary Keychain when binding a private-key identity.
`Path.GetTempPath()` uses `TMPDIR`; runtime creation uses an unpredictable
GUID `.keychain` name. Final release calls `SecKeychainDelete`, suppressing errors.
This is **not store-free**. Kill/crash or suppressed deletion errors can leave
private-key residue; disposal and directory removal are **not secure erasure**.
No external stores are enumerated or modified by fixture code.

Only the native branch creates an unpredictable mode-0700 owned run directory.
Before spawn the owner prints its exact path (non-secret recovery metadata), and
sets child `TMPDIR` to exactly that directory. The Unix socket also lives there;
Go removes its own socket on normal exit. .NET never recursively deletes the
directory or any Keychain. Fixture-controlled diagnostics contain static stage,
numeric mode and booleans/counts only. The first native trial demonstrated that
an unhandled runtime exception can bypass this control and reach inherited
stderr; bounding/sanitizing that channel remains necessary before another run.
No credential values appeared in that trial output.

The owner registers Darwin kqueue exit observation while the session leader is
still unreaped, signals its owned group before the sole wait, and never signals
after reap. An inherited Go witness pipe provides nested-child evidence without
process enumeration. Setup, timeout, interrupted wait, signal or witness failure
cannot yield PASS. Only after confirmed cleanup may the owner inspect whether
its owned directory has any entry; it prints presence only, not entry names or
contents. Any residual entry fails closed and retains the directory. Even a
confirmed process failure with an empty directory retains it. Process uncertainty
retains the directory **without inspection**. Only successful execution plus
confirmed cleanup plus an empty directory permits nonrecursive `rmdir` and PASS.
A removal/inspection error also prevents PASS. No residual Keychain is deleted.

An abrupt owner crash may prevent reporting/cleanup altogether. The printed
parent path supports separately reviewed recovery; it is not evidence that
runtime deletion succeeded, nor authorization for broader store searches.
Offline fake checks establish none of the native lifecycle or callback behavior.

No offline PASS establishes native certificate handling, possession proof,
application-data suppression, RPC acceptance or production authorization.
