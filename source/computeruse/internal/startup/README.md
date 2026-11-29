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
3. `LaunchDetached` must establish a shared launch reservation before any spawn
   can occur. Return its fresh incarnation on successful handoff. Release the
   startup exclusion before waiting. The broker itself must acquire and hold a
   scope-wide singleton through readiness publication and its entire lifetime.
4. Reservation must survive release, caller cancellation and launcher death.
   Until safe handoff, other clients must see Starting or Uncertain, not Absent.
   A failed/ambiguous spawn cannot clear that protection. If a launcher dies
   before spawn or during handoff, the reservation may remain unresolved; its
   reconciliation needs separately reviewed native recovery policy. This slice
   deliberately prefers unavailable over duplicate launch.
5. Wait only for the selected incarnation. Disappearance or a different
   incarnation fails closed. Even an authenticated successor is not silently
   substituted. There is no same-call retry and no automatic recovery loop.

A local mutex is insufficient. The fake's shared exclusion and reservation
model these obligations but do not implement OS interprocess exclusion or
launcher-death durability. A real adapter is unsafe unless the native primitive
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
No native authentication, detached process survival, durable reservation,
listener, stores, desktop/driver, install, signing or permission tests run here.

Native session authority, credentials/bootstrap, reservation recovery, default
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
