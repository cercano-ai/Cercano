# Disposable macOS Go/.NET Keychain interoperability fixture

**Live trial blocked on cross-process read; owned-item cleanup confirmed (2026-11-28).**
Implementation and independent review used compilation and synthetic tests only;
the parent subsequently performed one approved live run, recorded below.
This is an isolated developer test, not a production credential adapter, shared
master-secret design, authentication policy, enrollment, mTLS, or desktop grant.
Production identity keys remain per executable; exchanging only public material
is still the proposed production direction. The deliberately shared bytes here
are disposable synthetic test data, not private keys or existing credentials.

Read constraints: root `AGENTS.md`, prior `computer-use-keychain` probe/harness/
README, and effort `local-auth-direction.md`, `onboarding.md`, `spec.md`. Nothing
outside this fixture is modified. No new package dependencies or downloads.

## Offline continuity slice (2026-11-28)

**Pure orchestration/fake support only; native multiprocess continuity remains
blocked.** `continuity.py` models separate owner-create → owner-exit →
restart/read → replacement/read → cleanup phases. Replacement means a planned
alternative owner executable reading the **same** synthetic value, never replacing
credentials after an error. No shipped identifiers, packaging or signing identity
has been selected. Fake owner objects are not OS processes.

```sh
# Python-only, bounded to 10 seconds; no SDK, Keychain or native API calls:
python3 -B verification/computer-use-keychain-interop/run.py --continuity-self-test
# Also included in the existing offline build + self-test mode:
python3 -B verification/computer-use-keychain-interop/run.py --self-test
```

The immutable in-memory record holds only validated fixture service/account
selectors, at most five phase/results, ownership, failure and cleanup categories.
It has no credential field, serialization, resume/import path or native adapter.
The selectors retain the existing full UUIDv4 fixture-only namespace; generic
password class, non-synchronizable selection and no-UI behavior remain fixed
native invariants, not caller-selectable configuration. Synthetic bytes exist
only in the fake store's memory and use the existing public-selector SHA-256
`first` recipe. Neither bytes nor exception details enter the record or output.

- Only an explicit successful create (presence-only absence followed by successful
  Add) establishes **simulated** ownership. Failed, duplicate, throwing, malformed
  or ambiguous create stops without any read/replacement/cleanup authority.
- Exit is a separate required phase. No next owner, replacement or cleanup may
  start without confirmed termination of the prior process. Unconfirmed exit is
  blocked/indeterminate, including an otherwise successful read result.
- Successful read results represent exact comparison plus the existing per-owner
  save/disable/verify/restore no-UI contract. This model does not implement or
  empirically verify that contract; existing Go/.NET fake tests still test its
  actual guard code. Only successful restart/read advances to replacement/read.
- Failed or unknown reads with confirmed exit go only to one owned fake cleanup;
  no create, update, recovery, regrant, alternate reader, or retry occurs. Without
  confirmed exit cleanup is blocked to avoid racing an active owner.
- Cleanup success represents exact delete, missing-after, no-UI restoration and
  process exit. Cleanup failure is residual/indeterminate, never retried. Confirmed
  cleanup after an earlier failure does not turn the trial into PASS. Reordered,
  replayed and post-terminal phases are rejected. Callback exceptions lose exit
  certainty and are conservatively blocked, with details suppressed.

**Why no native runner:** existing Go/.NET native lifecycle ownership is proven
only by successful Add in the still-running creator, which also performs cleanup.
Exiting that creator discards this proof. A selector, successful read, process ID,
argv claim or synthetic phase record cannot authorize a new native cleanup owner.
This slice does not invent durable ownership transfer, authenticated handoff or
crash recovery policy. There is no native continuity flag or standalone native
cleanup command. Existing live modes remain explicit opt-in and unchanged; they
are not continuity modes. A separately reviewed ownership/cleanup design and
explicit live authorization are required before implementing native multiprocess
execution. Parent/process death and ambiguous Add remain unresolved native gates,
not automatically recoverable conditions.

Validation: `--continuity-self-test` and `--self-test` both exited 0. Eight Python
tests (including phase × failed/unknown × stopped/unconfirmed subcases) cover
ordering, ambiguity, exception/malformed responses, collision, failed comparisons,
cleanup and distinct in-memory owners. The integrated command also passed Go cgo
build/tests and offline .NET restore/build/self-tests, with 0 build warnings/errors.
The installed .NET SDK emitted bookkeeping records for already-installed workload
packs; no installer/download command was invoked. No live Keychain/session calls,
signing command or optional signing hook, installation, permission/desktop action,
network access or production authentication was performed. Build directories were
removed by the existing harness. These results establish **fake phase sequencing
only**, not real process, Keychain, restart, replacement-binary or upgrade continuity.

## Commands from worktree root

```sh
# Default and explicit safe mode: compile, never execute consumers.
python3 -B verification/computer-use-keychain-interop/run.py --compile-only
# Build + memory-only tests; no Security store or interaction-control API calls.
python3 -B verification/computer-use-keychain-interop/run.py --self-test

# Parent ONLY after review; LIVE access to one disposable synthetic item:
python3 -B verification/computer-use-keychain-interop/run.py --run-approved

# Parent ONLY after review; separate LIVE .NET-owned disposable lifecycle:
python3 -B verification/computer-use-keychain-interop/run.py --run-dotnet-approved
```

Requires installed macOS SDK/C compiler, Go 1.26+, .NET 10 SDK, Python 3. No
`security` CLI, installer, signing command, ACL changes, unlock, prompts, network,
production imports or host credential probe. Ordinary compiler/linker output is
not a stable shipped signing identity. Go uses local toolchain, disabled proxy/
sumdb and no modules; NuGet sources are cleared, audit disabled, no PackageReference.
All intermediate/build caches are in a fresh fixture-local `.build-*` directory,
removed on normal exit. SDK/runtime tools themselves are installed externally.
Core dumps and .NET diagnostic/minidump generation are disabled for children.

## Cross-process lifecycle and safety review points

1. Harness generates independent cryptographically random UUIDv4 service/account
   suffixes, with fixed `cercano.computeruse-interop.service.` and `.account.`
   prefixes. Both consumers validate complete names before native operations.
   Selectors are printed/flushed **before any possible Add**, never values.
   Every selector has generic-password class, full service/account,
   `synchronizable=false` and authentication-UI **Fail**. Default user Keychain
   search/storage path is used; no search-list, accessibility, access-group,
   entitlement, Data Protection or ACL changes are made.
2. Go creator independently saves process interaction state, disables it and
   verifies disabled readback before any SecItem operation. The .NET process does
   the same independently. Each restores and verifies the saved state in its exit
   funnel, even after failed disable/readback. A failed check blocks store calls;
   restoration failure blocks PASS. Native status numbers are retained; only
   `errSecItemNotFound` (-25300) is absence. No retry with UI or fallback.
3. Creator checks missing-before with **no data return**, then Adds once. Only
   successful Add establishes ownership. Collision, duplicate, denial or any failed
   Add means **no worker, update or cleanup**. Successful ownership is retained
   only in that still-running creator, not inferred from another process's argv.
4. Creator reads its initial bytes and emits READY. Only then harness starts the
   independent .NET P/Invoke worker. Worker reads/compares first bytes, updates
   **data only**, then reads/compares second bytes. Go re-reads the second bytes
   only after successful worker exit. Values are 32-byte SHA-256 results over
   random public service + newline + account + newline + `first`/`second`.
   This gives identical independently computed synthetic bytes without passing
   credential values in argv, environment, files, logs, or application IPC.
   These deliberately reproducible test bytes are NOT suitable credentials.
5. Creator always attempts one exact owned delete after success or peer/read
   failure, then missing-after on successful delete (also checks absence after
   delete-not-found, but reports FAIL). Denied delete is residual and never retried.
   The cross-process worker mode cannot create or delete. There is no standalone cleanup mode.
   Cross-process ACL denial is an expected possible **BLOCKED/FAIL** result:
   **do not approve prompts, edit ACLs, sign/install binaries as a workaround,
   retry with UI, or reinterpret denial as absence.** Stop/report unexpected UI.
6. Harness gives Go build/tests 120 s each, .NET restore/build 60 s each, creator
   readiness 10 s, worker 10 s, creator completion 10 s. Creator also bounds its
   command wait to 25 s. On failure the harness stops the worker before requesting
   creator cleanup; waits 5 s, then TERM/5 s/KILL/5 s only for its owned groups.
   Selectors are reprinted on failure/timeout. No automatic subsequent trial or
   cleanup is performed. Preserve selector output and delete/missing-after evidence
   for parent review; unconfirmed cleanup is **INDETERMINATE**, never PASS.

Go uses cgo Security/CoreFoundation directly. .NET uses independent direct
P/Invoke to system frameworks (no Go/C shared library), pointer-sized CFIndex/
CFTypeID and byte-sized Boolean. Exported CFString constants are dereferenced;
CF dictionary callback structs use export addresses. Retaining dictionaries own
inserted objects; CF objects are released in finally/defer-style funnels. Read
results are type/length checked before comparing. Go fake lifecycle exercises
collision, duplicate/add denial, read/peer denial, wrong update, residual deletion,
no-UI save/disable/verify/restore failures and selector rejection. .NET self-test
checks selector validation and phase separation without loading native bindings.
Memory tests do not validate actual P/Invoke ABI, ACL behavior or native queries.

## Limits and interpretation

- Cross-process mode covers only Go-create -> .NET-read/update -> Go-read/delete,
  not the reverse creator direction. The separate .NET-only mode below is not an
  interoperability test. Using `dotnet Interop.dll` tests this framework-hosted process,
  not a published apphost, packaged .NET app, stable signing or upgrade continuity.
- No existing item data is requested during presence checks. No enumeration or
  broad selector exists. Direct manual invocation of consumers is unsupported;
  the worker's ownership precondition comes from this parent harness, not an
  authenticated production protocol. Same-login hostile replacement, selector
  races and malicious harness commands are outside the approved trust boundary.
- Forced kill, parent crash, machine failure, a native API that blocks despite
  no-UI controls, or Add's success-to-bookkeeping window can leave residual data.
  UI restoration cannot be guaranteed after process death. If the harness itself
  is killed, its children may outlive it; creator's wait is bounded, but native
  calls are not intrinsically cancellable. No atomic CRUD or guaranteed cleanup
  claim is made. Native no-UI settings are defenses, not empirical proof that every
  macOS/security-agent version never displays UI.
- Managed/native immutable copies cannot promise complete zeroization. Mutable
  .NET value/read buffers are cleared; native objects are released. Synthetic
  bytes may remain in runtime/OS memory. No secret-bearing diagnostics are emitted.
- Passing proves one disposable byte-level cross-process lifecycle on this host,
  not production authentication readiness, key isolation, TLS signing, locked-store
  behavior, native session binding, shipped permissions or platform acceptance.

## Implementation validation (2026-11-28)

`python3 -B verification/computer-use-keychain-interop/run.py --self-test` passed:
Go cgo build; offline .NET restore/build (0 warnings/errors); Go in-memory tests;
.NET synthetic tests. Installed tools reported Go 1.26.3 darwin/arm64 and .NET SDK
10.0.401. No live Keychain or interaction-control calls were run during implementation
or independent review.

## Approved parent live result (2026-11-28)

One invocation of `python3 -B verification/computer-use-keychain-interop/run.py
--run-approved` exited 1 in 3.909 seconds. Compilation passed; .NET build reported
zero warnings/errors. The installed .NET SDK also emitted workload installation-record
bookkeeping messages for already-installed packs; no package download or installer
was invoked, but zero SDK bookkeeping writes are not claimed.

- Go saved, disabled and verified interaction state: status 0.
- Missing-before: -25300; create and exact creator readback: status 0.
- .NET saved, disabled and verified interaction state: status 0.
- First .NET read: **-25293**. The worker stopped without update or a permission
  workaround. This is a native failure result, not proof of its precise ACL cause.
- .NET restored and verified interaction state: status 0.
- Go deleted the owned item: status 0; missing-after: **-25300**.
- Go restored and verified interaction state: status 0.

Exact disposable selectors retained for evidence:

- Service: `cercano.computeruse-interop.service.2dd977b4-9c23-4512-9c79-68e2dd9dce51`
- Account: `cercano.computeruse-interop.account.9bad21f5-e0c9-491b-be83-e05ab89e6465`

The harness conservatively printed its general BLOCKED/INDETERMINATE diagnostic;
the specific delete/missing-after results confirm cleanup for this run. No residual
item was reported by the creator. No retry, permission change or signing workaround
was performed. Cross-process interoperability **did not pass**. This does not show
that independent per-client credentials are unusable or that production needs
cross-client private-key sharing. Choosing another identity/launch configuration or
performing another live trial requires separately scoped review and approval.


## Separate .NET-only disposable lifecycle (implementation; not live-run)

`--run-dotnet-approved` is mutually exclusive with all other harness modes. It
builds the fixture offline as before, but executes **only one .NET consumer**, not
Go, and does not reuse the prior live selectors or evidence above. The harness
generates and flushes a fresh independent random UUIDv4 service/account pair.
The default remains compile-only; `--self-test` uses only fake/memory backends,
never Security store or interaction-control calls.

The new mode saves interaction state, disables and verifies it, then performs a
presence-only exact precheck (NULL result pointer, no data/attribute/ref return).
Only -25300 means absent. Only successful `SecItemAdd` grants ownership. Collision,
precheck denial, duplicate, failed or throwing Add never permit read, update or
cleanup. After successful Add, the same process reads/compares initial synthetic
bytes, updates data only, and reads/compares updated bytes. Its finally funnel
attempts exactly one owned delete even after read/update failure or exception,
then checks absence on delete success (or delete-not-found, which still fails).
Every query retains exact generic-password service/account, synchronizable=false
and authentication-UI Fail. No enumeration, existing data reads, ACL, signing,
installation, accessibility, search-list or production-policy changes are made.
Interaction restoration and readback verification are attempted after every saved
state, including failed disable/verification; failed restoration cannot PASS.

The .NET subprocess has a 10-second overall deadline, followed on timeout or
interruption by the existing TERM/5 s/KILL/5 s bound. Forced termination may bypass
managed finally blocks: absence and interaction restoration are **not guaranteed**.
The harness reprints exact selectors on any failure/interruption; retain those and
native delete/missing-after/restore evidence for parent review. No automatic retry,
cleanup process or permission workaround exists. A failed/throwing Add can be
indeterminate but never grants cleanup ownership. Add's success-to-bookkeeping
window, malicious replacement, native blocking, host crashes and memory-copy
zeroization limitations remain as above. Values are never logged or written to
files; only public selectors/statuses/boolean comparisons are emitted.

Passing would establish one framework-hosted .NET process's own disposable CRUD
lifecycle, **not** cross-process sharing, published apphost/signing continuity,
production readiness, or a remedy for the recorded cross-process read failure.

Validation for this extension (2026-11-28): offline `--self-test` exited 0; Go build
and existing fake tests passed; .NET restore/build passed with 0 warnings/errors;
46 .NET fake cases passed across initially enabled/disabled interaction states.
Cases include precheck collision/denial, duplicate/denied/throwing Add, read/update
failure/exception, wrong update, denied/throwing/missing delete, non-absent/denied
postcheck and interaction save/disable/verify/restore failures. Tests assert no
unowned cleanup/data access, one owned cleanup, gating, no retries and restoration.
Installed SDK emitted bookkeeping records for already-installed workloads; no
installer or download command was invoked. **No live/native store or interaction
calls were run for this extension. Parent review precedes the single live run.**

## Approved .NET-owned live result (2026-11-28)

Parent ran `python3 -B verification/computer-use-keychain-interop/run.py --run-dotnet-approved`
exactly once after independent safety review. Exit 0; build and trial took 7.186 seconds.
The .NET build had zero warnings/errors. The SDK emitted bookkeeping installation-record
messages for already-installed workload packs, as in the earlier trial.

Save/disable/verify interaction all returned 0. Presence-before returned -25300.
Create, first read, update, second read and delete all returned 0; both exact-data
comparisons were True. Presence-after returned -25300. Restore/verify interaction
both returned 0. Final result: `dotnet-lifecycle=PASS`.

Disposable selectors (no credential values):

- Service: `cercano.computeruse-interop.service.44a123d5-d3d1-4124-a325-165d36fefee4`
- Account: `cercano.computeruse-interop.account.9914d751-9c87-43f1-a3b0-162da4b7572f`

No retry, ACL change, signing change or permission workaround was performed.
Cleanup was confirmed by delete and missing-after. This proves only this single
framework-hosted .NET process's disposable native lifecycle on this machine. It
does not reverse the earlier cross-process failure, prove restart/upgrade identity
continuity, signed-package access, locked-store behavior, production authentication,
or Windows support. Independent per-client storage is feasible in this narrow trial;
production identity and lifecycle gates remain unresolved.
