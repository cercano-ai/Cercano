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
tests (including bounded diagnostic draining and failure-path lifetime ownership), and Python mocked process-ownership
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

## Optional accepted-peer close barrier (offline fixture experiment)

Immediate TLS close after the 24-byte preface remains the default. An explicit
`--accepted-close-barrier` option on the Python verifier requires the separate
`--native-approved` gate; it does not authorize a new trial. No native run was
performed for this slice. Receive/dispose overlap remains a hypothesis, **not a
proven cause** of the recorded crash, and managed drain does not join unexposed
native receive callbacks.

Only the two accepted modes use this protocol; rejection, throw, unknown-client,
fresh connections, and the one-connect/no-retry rule remain unchanged:

1. `start-close-barrier`, `probe`, and `finish` preserve the existing held-read
   and callback-release gates.
2. Go reports the full preface result with `PeerOpen=true` before initiating
   close. This is a server-ownership snapshot, not a claim that the remote side
   cannot close or that native callbacks have stopped.
3. The controller closes callback admission and requests cancellation/drain of
   the retained HTTP task and owned synchronous cancellation dispatch. It must
   finish within an independent three-second cleanup budget. Unexpected HTTP
   success is still failure; intentional cancellation is not suppression evidence.
4. Only successful drain permits literal `release-close`. Go closes TLS and
   acknowledges `PeerOpen=false`; a failed close, invalid command, EOF, timeout,
   missing preface, or missing acknowledgement cannot pass.

**Consequential fixture-only choice:** if drain blocks, the controller fails via
its existing no-unwind process exit, rather than releasing the peer to help the
request finish and retrying drain. Independently, Go allows six seconds after the
preface snapshot for release, then closes the raw connection (avoiding a TLS
close-notify write on failure) and records failure. This timeout is not a
successful release even if a late command arrives. The existing 60-second Go
lifetime and outer group/witness cleanup remain fallbacks if control input stalls.
Successful release uses normal TLS close; no new production close policy exists.

Offline evidence: a `net.Pipe` preface reader demonstrated an open peer before
release, EOF after release, and forced close/failure for invalid control, control
EOF and an independently triggered timeout. Managed fake-controller tests cover cancel
requested while the request remains active, release only after drain, no release
on deadline, and no acceptance of unexpected HTTP success. Existing suppression,
callback/cancellation ownership, diagnostic privacy and process-owner tests still
run unchanged. These tests exercise no TLS or stores and do not establish native
acceptance, native callback quiescence, or a crash fix.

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
directory or any Keychain. The first native trial demonstrated that an unhandled
runtime exception can bypass managed catch and reach inherited stderr. The native
owner's `Popen` directs stdout and stderr to `DEVNULL`, following
`verification/computer-use-observation/trial.py`'s child-boundary pattern. This
retains zero raw text bytes and cannot block on a full stderr pipe; it suppresses
unhandled runtime output rather than trying to redact unknown formats. Only
parent-controlled status/recovery messages and validated fixed-vocabulary stage
summaries reach logs. No raw diagnostic file is created. The .NET reader of the nested Go child's
stderr now drains fixed 1,024-character chunks and retains only a presence bit;
nonempty stderr still prevents PASS. No credential values appeared in the recorded
trial output.

## Bounded stage channel (offline-verified; not a native crash fix)

The owner passes a separate `TLS_FIXTURE_DIAGNOSTIC_FD`, never the cleanup
witness FD. Managed progress publishes three-byte records: allowlisted stage ID
(1–14), mode encoded as mode+1 (0–4), and event (1=progress, 2=caught failure).
The producer flushes before the next operation and caps emission at 128 records
(384 bytes, below the pipe's atomic-write minimum); no variable-length fields
exist. Advisory setup/write failures are suppressed without exception text.
The owner reads nonblocking after final group signalling/wait, retaining at most
385 bytes, validates every field and reports only fixed vocabulary, for example:

```
diagnostic=valid last=held-observation mode=1 event=progress
```

Missing, malformed, oversized, and I/O-error channels get fixed statuses. The
last fully validated prefix record can still be reported with an invalid status;
unrecognized bytes are never decoded or printed. No diagnostic EOF is required.
A fatal crash cannot emit its own failure event: `last` means only the last
reported transition, not the crash cause or completion of that operation. Hard
budgets can truncate later progress. Both ends' stage IDs must stay synchronized.
Raw exceptions, credentials, certificates, payloads, and arbitrary child text
never enter diagnostic output.

Diagnostics are printed on owner failure only. They cannot confirm process
cleanup, authorize directory inspection/removal, or change any PASS predicate.
A `complete` record does not establish PASS; missing/malformed diagnostics do not
override independent exit, witness, process-group, or residue checks.

Before further edits, an offline probe of the HEAD implementation sent a
stage-like stderr message and the `G` cleanup witness, then exited 7. It produced
only `fixture failed; residual process status unknown`, with neither a stage nor
a diagnostic attribute. This reproduces information loss, not a native fault or
the reason cleanup was unconfirmed. Alternatives considered were parsing stderr
(rejected: arbitrary runtime text) and extending the witness (rejected: mixed
cleanup/diagnostic contracts). The separate bounded channel preserves both
privacy and evidence boundaries.

Synthetic regressions cover SIGKILL after published progress, absent versus
present cleanup witness, malformed/oversized/missing records, partial I/O failure,
read budgets, stdout/stderr suppression, and diagnostic independence from PASS.
The offline managed `--self-test` also verifies actual wire emission without
sockets, TLS, or certificate stores. None of this establishes native acceptance
or resolves the previously observed receive-callback crash.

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
- The original controller/assertion/timeout failure path allowed `WaitAsync` to
  stop waiting without completing `pending`, then disposed client/handler/gate.
  An offline regression-first reproduction used the real gate plus a fake
  request: after canceling only the wait, gate disposal occurred while both
  callback and request were active; the callback later hit its five-second gate
  timeout. This confirms the managed fixture ownership defect, **not** the cause
  of the recorded runtime null dereference.

### Bounded managed lifetime ownership

Each mode owns a private request cancellation source and retains `pending`
through its `finally`. Only its `CancellationOwner` may cancel that source: both
an overall-token registration and cleanup request the same cached worker task,
which executes synchronous `Cancel` and completes only after cancellation callback
dispatch returns (or faults). Cleanup also asynchronously unregisters/joins the
overall-token registration. This is explicit dispatch ownership, not an assumption
that a second `CancelAsync` joins cancellation already initiated elsewhere.
Cleanup closes callback admission (late callbacks return false without touching
the disposed event or calculating a pin), releases held validation with rejection,
and requests cancellation. A separate three-second budget, independent of the
potentially canceled overall token, joins the request, the retained cancellation
dispatch and overall-token registration, and all admitted validation callbacks
before scoped request/client/handler/gate disposal. Validation ownership includes pin calculation
and its cloned leaf/public-key scopes. `Gate.Dispose` refuses active users; closing
and late release are idempotent. Expected request failures are observed rather
than treated as a drain failure; successful late responses are disposed as well.

If the budget expires or cancellation callbacks fail, the native fixture exits
nonzero via `Environment.Exit`, deliberately **without managed resource unwind**.
This avoids disposing shared identities or per-mode resources under known-active
managed work. The unchanged outer process-group/witness owner remains responsible
for bounded process cleanup and private-directory containment/retention. Abrupt
exit may leave temporary identity residue; it never authorizes deletion or a PASS.
The three-second budget and abrupt-exit fallback are fixture-only choices, not a
production teardown policy. The fallback itself is not executed by offline tests.

Deterministic regressions use independent fake pin/callback, request and deadline
barriers, not sleep-based timing: controller assertion, canceled wait and timed-out
wait; callback-before-request and request-before-callback completion; callback pin
failure; late callback/release; no request; successful/canceled/faulted request;
close releasing an already-held callback; cancellation-callback joining/failure;
and budget exhaustion withholding fake
handler disposal. A regression-first offline run specifically reproduced the
linked-source defect: with externally initiated cancellation blocked in a held
callback and an already-completed request, cleanup returned `True` while the
external dispatch task was still incomplete. The regression now closes/drains the
gate before cleanup and requires a deadline to return false while cancellation is
held. After release it checks successful drain or persistent callback failure,
and exactly one dispatch. Additional cases cover an already-canceled overall
token and repeated cleanup joining a still-held cleanup-initiated dispatch after
budget exhaustion. Barriers, not scheduling delays, control these checks.
All checks run without TLS, sockets, certificates or stores.
They prove managed admission/drain ordering only. Completion of the HTTP task and
managed validation callbacks still does **not** prove quiescence of native receive
callbacks; peer-close timing and runtime receive-context lifetime remain unresolved.

Regression-first verification reproduced synthetic child diagnostic leakage on
both zero/nonzero exits, then passed with OS-boundary suppression. A fake .NET
reader rejected the prior unbounded `ReadToEndAsync`, then passed with chunked
reading (empty and 1 MiB synthetic inputs). The default offline verifier passed
Go tests/build, locked .NET restore/build (zero warnings/errors), fake callback/
diagnostic tests and nine Python tests. Those earlier results establish diagnostic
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

## Offline diagnostic validation — 2026-11-29

Reproduced the loss against the HEAD verifier loaded in memory (without reverting
worktree changes): a synthetic Python child wrote stage-like stderr, wrote `G`
to the witness pipe and exited 7. The owner reported only `fixture failed;
residual process status unknown`, `cleanup_confirmed=False`, and no diagnostic
attribute. This does not establish why cleanup was unconfirmed.

Retained the separate bounded diagnostic channel rather than parsing arbitrary
stderr or overloading the cleanup witness. Additional offline regressions verify
that invalid managed arguments emit only the fixed `arguments` failure record
(before any native work), and that a synthetic diagnostic writer exceeding pipe
capacity cannot block owner cleanup or substitute for the cleanup witness.

Validation command from the repository root:

```sh
python3 -B source/computeruse/scripts/verify_tls_app_interop.py
```

Exit 0: Go fixture tests/build passed, locked .NET restore/build completed with
zero warnings/errors, managed fake checks passed, and all 16 Python tests passed.
Synthetic cases include SIGKILL, malformed/oversized records, bounded reads,
I/O errors, stderr suppression and independent cleanup/PASS predicates. Native
TLS was not executed. Last-reported progress is not proof that a stage completed
or evidence of a crash cause. The underlying native failure remains unexplained.

No offline PASS establishes native certificate handling, possession proof,
application-data suppression, RPC acceptance or production authorization.

### Parent cleanup diagnostics (offline reporting only)

Failures now include a fixed-field `parent` summary alongside the bounded managed
progress diagnostic. It reports the first failing phase, exit-event classification,
group-signal outcome, wait outcome, witness classification, and resource-close
outcome for ownership resources. Advisory diagnostic-pipe close errors remain
ignored as before and are not covered by that field. Values are allowlisted; exception text, identifiers and witness bytes are
never rendered. Nonzero exit and invalid/missing exit events still fail the trial,
but alone do not revoke an otherwise confirmed cleanup barrier. Signal, wait,
witness or cleanup uncertainty still prevents directory inspection.

A managed `complete` marker never overrides these independent requirements.
Synthetic tests cover complete markers paired with parent failures, missing or
duplicate witness markers, missing EOF, read/select failures and close failures.
This reporting cannot reconstruct the earlier native failure or prove a native
crash fix. No native rerun or retained-directory inspection accompanies this change.
