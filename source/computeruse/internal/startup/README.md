# Detached first-client startup coordinator

The user approved detached first-client startup (2026-11-28); see
`efforts/cua-computer-use-integration/startup-comparison.md`. This is reusable
production-source orchestration with an injected trusted platform, not a native
launcher, listener, verification-only fixture, or desktop authorization system.
It is not yet wired into the CLI or broker service.

## Small trusted boundary

Trusted composition supplies one `Platform` already bound to the selected
runtime scope, then calls `New` with explicit limits and `Ensure(ctx)`. There is
no wire-facing scope label, `Validated` boolean, endpoint, credential, executable
path, or process handle. `ValidateScope` must establish native scope authority;
a stub returning nil is not authentication. Probe, exclusion and wait adapters
must maintain/revalidate that binding as native scope state changes. They must
never interpret connection failure, failed authentication, stale publication,
or an untrusted readiness label as proof of absence or compatibility.

`Observation` distinguishes Absent, Starting, ReadyCompatible, Incompatible,
Uncertain and Unsafe. The zero outcome is Uncertain. ReadyCompatible means the
trusted adapter authenticated the specific scoped incarnation and negotiated
compatibility; it is not desktop permission, consent or attachment. Fixed-size
incarnations are opaque and format redacted. Adapters must reject identity
substitution, not merely copy an incarnation supplied by a peer. Incompatible,
Uncertain and Unsafe return without launching; platform errors become static
redacted errors plus Uncertain. Callers must inspect both outcome and error.

## Launch and ambiguity

1. Validate scope and discover. Existing Starting candidates are waited on;
   ready or refused candidates do not cause launch.
2. Only Absent proceeds to scoped **interprocess** startup exclusion. Recheck
   discovery under that exclusion; a winner published during acquisition is
   respected. Only this second platform-established Absent permits one attempt.
3. `LaunchDetached` reserves before spawn. The selected Darwin mechanism is an
   inherited kernel lifetime flock, not durable orphan records. The broker adopts
   that same ownership before publication and retains it through its lifetime.
4. Reservation is continuous while any launch-capable continuation or broker can
   publish/serve, across exclusion release, cancellation and launcher death.
   Pre-fork death with no survivor may release kernel ownership. Spawn or endpoint
   error alone never proves absence; native evidence must exclude all surviving
   owners/continuations. There is no orphan-record reconciliation mechanism.
5. Wait only for the selected incarnation. Disappearance or a different
   incarnation fails closed. Even an authenticated successor is not silently
   substituted. There is no same-call retry and no automatic recovery loop.

A local mutex is insufficient. The fake's shared exclusion and reservation
model these obligations but do not implement OS interprocess exclusion or
native handoff. A real adapter is unsafe unless the native primitive
can meet the reservation/lifetime handoff contract. A later Ensure call must
also see ambiguous reservations; the coordinator alone cannot enforce that
across processes. Release must never kill, unlink or reset shared state.

## Bounds and cancellation

Limits have no defaults: Timeout is positive and at most five minutes;
Observations is 1–1024 waiting observations (in addition to initial discovery
and optional recheck). These are caller-wait safety caps, **not idle timings**.
Wait must block for a change or revalidate readiness rather than busy poll.
All platform calls must promptly honor context and Release must be bounded;
the core does not leak goroutines to conceal a noncooperative adapter.

Caller cancellation/deadline ends waiting, never the broker's lifetime. The
launch context gates launch admission only; native code must not use it as a
child-process lifetime context. Cancellation racing with admission can still
leave a running broker. No kill/replacement operation exists in this API.
A Starting result with ErrStopped/ErrLimit is not proof of broker failure;
an ambiguous launch error is not proof that no process started. Even after
caller departure other clients can observe the reservation and attach when
ready. Ensure performs no logging and discards raw platform errors.

## Verification and gaps

Fake-platform tests exercise concurrent independent coordinators with shared
exclusion, ready/no launch, starting/no duplicate, discovery recheck races,
incompatible/uncertain/unsafe refusal, scope rejection, probe/exclusion/recheck/
launch/wait errors, retained reservation after ambiguous spawn, cancellation
before and after launch, bounded wait, disappearance and incarnation mismatch.
The coordinator tests establish no native authentication, detached process survival,
listener, stores, desktop/driver, install, signing or permission tests run here.

Native session authority, credentials/bootstrap, default
idle timings, endpoint protection, executable trust and platform launch details
remain unselected. Native implementation and macOS-first acceptance must verify
these seams, especially launcher death during reservation-to-broker handoff.
Windows acceptance remains deferred. No spec or plan changes accompany this
slice.

Focused offline checks (repository root; existing scripts/cache environment):

```sh
python3 -c "import sys; sys.path.insert(0,'source/computeruse/scripts'); import common; common.run([common.GO,'test','-race','./internal/startup','-count=20']); common.run([common.GO,'vet','./internal/startup'])"
```

Result: PASS, race tests `ok cercano/source/computeruse/internal/startup`;
vet exited 0 with no diagnostics. `common` sets GOTOOLCHAIN=local, GOWORK=off,
GOPROXY=off, GOSUMDB=off and existing component build/module caches. No downloads
or broader native/.NET/toolchain gates are invoked.

## Isolated Darwin descriptor primitive

`lifetime` is unwired production-source machinery for caller-validated, already
open stable regular-file inodes. No production protected-path opening, session
selection, discovery/auth adapter, broker or driver is implemented. The trusted
caller must protect the inode/path from replacement and hostile access, validate
scope and local filesystem semantics, and exclusively transfer the file wrapper.
Acquire/Adopt consume the file only on success; failure leaves it caller-owned
(possibly with CLOEXEC set). Contention and all uncertain failures are static.
Adopt is trusted bootstrap, **not** proof of a lock: it never reacquires.

Owner is an opaque interface sharing one synchronized state even when copied.
It exposes no borrowed descriptor. Start temporarily appends to ExtraFiles at
fd `3+len(cmd.ExtraFiles)`, retains a strong parent reference and serializes Close
until Start returns, then restores the slice. It does not reap or close ownership.
The caller exclusively owns the command during Start and records/reaps children.
Close only closes; `LOCK_UN` would unlock the shared inherited lock and is unsafe
(as in the existing server filelock release closure). Adoption sets CLOEXEC before
any further spawning; explicit ExtraFiles transfers are still possible.

Installed macOS SDK flock(2) documents fork/dup references to one lock and shared
explicit unlock; execve(2) documents descriptor retention except CLOEXEC. SDK
sys/file.h and sys/fcntl.h constants/signatures were checked. Disposable child-test
binary tests cover independent opens including the same process, unrelated close,
Setsid + ExtraFiles, parent close/child exit, failed missing-executable Start,
no-ExtraFiles control and adoption followed by an exec boundary. The last is an
exec-leak check, not a deployed broker/descendant acceptance test. No parent-crash
injection, production filesystem/path protection or native authority is proved.

Coordinated tests also race Start against concurrent alias closes, exercise
non-`*os.File` stdin/stdout/stderr callbacks across owner closure, and check
nonempty ExtraFiles slice/backing-capacity restoration on success and failure
without retaining the borrowed lock file. A race may legally either start an
inheriting child or return ErrUncertain after closure; successful children must
retain contention until exit. These probes do not prove every scheduler ordering.
Readiness/exit-pipe reads have local deadlines. Synchronous Kill/Wait cleanup
(and normal Wait) is bounded only by the overall `go test -timeout`, **not** by
an independent cleanup/reap deadline. Each child is directly recorded and reaped
once; cleanup never signals after reap.

Focused offline Darwin checks (root, no dependency changes/downloads):

```sh
python3 -c "import sys; sys.path.insert(0,'source/computeruse/scripts'); import common; common.run([common.GO,'test','-race','./internal/startup/...','-count=3','-timeout=60s']); common.run([common.GO,'vet','./internal/startup/...'])"
```

Latest review-gap validation (via `scripts/common.py` environment): PASS on
Darwin, `go test -race ./internal/startup/... -count=3 -timeout=60s`
(startup 1.209s, lifetime 15.626s); focused
`go vet ./internal/startup/...` exited 0 with no diagnostics. Offline only;
no native stores, broker, desktop, or network checks were run.
