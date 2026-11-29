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
tests (including bounded diagnostic draining), and Python mocked process-ownership
and synthetic Python-child stderr tests. It does not execute TLS,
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
stderr. The native owner's `Popen` now directs stderr to `DEVNULL`, following
`verification/computer-use-observation/trial.py`'s child-boundary pattern. This
retains zero diagnostic bytes and cannot block on a full stderr pipe; it suppresses
both fixture stage lines and unhandled runtime output rather than trying to redact
unknown diagnostic formats. Only parent-controlled status/recovery messages reach
logs. No raw diagnostic file is created. The .NET reader of the nested Go child's
stderr now drains fixed 1,024-character chunks and retains only a presence bit;
nonempty stderr still prevents PASS. No credential values appeared in the recorded
trial output.

## Offline crash investigation and limits

The recorded trial establishes a `NullReferenceException` in
`SafeDeleteNwContext.<FillAppDataBufferAsync>g__CompletionCallback|42_0`, not the
identity of the null object or the ownership sequence that caused it. This review
used that existing evidence and fixture source; it did not fetch runtime source,
rerun TLS, inspect retained artifacts or access Keychains. Earlier runtime-source
findings in `dotnet-macos-tls-findings.md` establish the opt-in backend and managed
validation ordering, not the receive-callback crash cause.

Fixture lifetime review:

- Client keys/certificates outlive all five modes and the Go-child cleanup block.
  The validation callback's cloned leaf/public key are scoped to synchronous pin
  calculation. There is no demonstrated early private-key disposal on the normal
  path.
- Each mode creates a new handler/client/gate. On normal completion the HTTP task
  has completed (expected HTTP failure), then the server result is read, before
  request/client/handler/gate disposal in reverse declaration order. Awaiting the
  HTTP task does **not** prove all native receive callbacks have quiesced.
- The Go peer deliberately closes TLS after reading exactly the HTTP/2 preface;
  it does not implement HTTP/2 responses. Peer close, HTTP/2 read failure and
  handler disposal can overlap native receive completion. That is a plausible
  stressor for a backend lifetime race, not proof that the fixture or runtime is
  responsible. The crash at the first accept does not establish whether it
  originated in that connection or a late callback from a preceding mode.
- On controller/assertion/timeout failure, `WaitAsync` can stop waiting without
  completing `pending`; unwinding disposes client/handler and eventually the gate.
  `Gate.Dispose` does not join callback users. A callback still waiting on its
  event is a plausible *failure-path* fixture lifetime hazard. The recorded crash
  does not show that path or connect it to the runtime null dereference. No gate,
  TLS backend, validation, connection-close or disposal semantics were changed
  speculatively.

Regression-first verification reproduced synthetic child diagnostic leakage on
both zero/nonzero exits, then passed with OS-boundary suppression. A fake .NET
reader rejected the prior unbounded `ReadToEndAsync`, then passed with chunked
reading (empty and 1 MiB synthetic inputs). The default offline verifier passed
Go tests/build, locked .NET restore/build (zero warnings/errors), fake callback/
diagnostic tests and nine Python tests. These results establish diagnostic
hardening only, not a crash fix or native acceptance. Callback quiescence,
peer-close timing and the runtime receive-context lifetime remain unproven;
a further native run still requires renewed authorization.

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
