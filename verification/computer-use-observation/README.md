# Bounded disposable-window observation trial — review artifact only

**Live synthetic verification passed on 2026-11-28 after cleanup-race repair;
not production integration or security acceptance.** See `trial-status.md` for
failed attempts, synthetic root-cause evidence and remaining limits. Default execution
compiles the Swift and Go helpers and runs synthetic offline tests only. It does
not launch AppKit, MCP, a daemon, or a capture. No commits are made by this harness.

```sh
python3 verification/computer-use-observation/trial.py
```

Only after parent review, the separately gated invocation would be:

```sh
python3 verification/computer-use-observation/trial.py --run-approved --socket /ABSOLUTE/EXISTING/PRIVATE.sock
```

There is deliberately no default socket, discovery, installation, permissions
repair, signing step, or daemon launcher. Do not run the second command during
review without explicit authorization. The bounded diagnostic retries recorded in
`trial-status.md` were separately authorized. If the operator cannot supply an already-running, appropriate private
endpoint, **stop**. Do not start a service to make this trial work.

## Proposed SDK interoperability branch — blocked, not callable

Preparation on 2026-11-28 stopped at the nested-child cleanup safety gate. No
`--sdk-transport` or `--driver` flag, worker executable mode, or SDK live branch
has been enabled. The existing offline default and original live path are
unchanged. The exact proposed parent invocation, **not implemented and not
approved to run**, is:

```sh
python3 verification/computer-use-observation/trial.py --run-approved --sdk-transport --driver /ABSOLUTE/EXISTING/cua-driver --socket /ABSOLUTE/EXISTING/PRIVATE.sock
```

The inspected `mcpstdio.NewProcess` implementation starts the transport with
`Setpgid: true`. Python's outer 35-second deadline cleans up only its recorded
child groups; killing a Go worker's group does **not** kill that transport group.
`NewProcess` returns an exchange with `Close`, but no public nested-process
ownership handle for the outer supervisor. A worker context deadline or SIGTERM
handler could call `Close` in cooperative execution, but cannot run after worker
SIGKILL or guarantee cleanup when the worker stalls. Constructor failure can
also return no exchange to the caller. Thus an outer timeout cannot safely
claim nested cleanup as confirmed. Constructor fixes alone must not be assumed
to solve supervisor ownership. No PID discovery, enumeration, broad group kill,
or public source API change was attempted to bypass this gate.

Before implementation becomes callable, review must establish safe nested-child
cleanup ownership under worker timeout using the permitted API and bounds.
Missing worker completion/Close confirmation must mean failure with cleanup
unknown (or failed), never PASS. Normal completion must call and successfully
finish transport `Close` before reporting validation success.

The deferred worker design is `mcpstdio.NewProcess` ->
`cua.ExecuteWindowObservation` -> exact synthetic marker and full in-memory PNG
validation. It must use only the explicitly supplied absolute driver/socket,
the Swift child's exact PID/WID, a unique session, and the existing explicit
observation/byte/time bounds; issue exactly one `get_window_state`; and perform
no help/status, input, enumeration, retries, session cleanup, or fallback.
Python must whitelist the worker environment to HOME/PATH/TMPDIR only, with the
transport inheriting only that environment. Raw responses/tree/PNG stay in
memory; worker output and errors must be boolean/static and redacted. Offline
fake-worker flag/diagnostic tests are required before enabling this design;
none are claimed for an unimplemented mode.

Any future live trial requires **new explicit approval**. Shared-daemon
retention remains unverified. This preparation provides no native/production
acceptance or live SDK interoperability evidence.

## Implemented cleanup-ownership slice (synthetic only)

**SDK LIVE MODE REMAINS DISABLED.** The historical proposal above is superseded
for future SDK work: use `mcpstdio.NewPipes` over parent-supplied streams, not a
worker-owned `NewProcess`. No callable SDK worker/live path has been added.

`ownership.py` is an isolated, synthetic-only Darwin parent-ownership scaffold,
not a replacement for the original live harness's process manager. It directly
forks both fake transport and fake worker into independently owned sessions.
A startup gate prevents child action until the parent registers kqueue
`NOTE_EXIT`. Observation does not reap: the parent sends its final group KILL
while the leader PID is still reserved, then enters the sole parent's bounded
`waitpid(WNOHANG)` reaping path.
There is no PID enumeration or signal (including signal 0) after reap.
A cooperating synthetic tree inherits a liveness pipe; EOF plus observed leader
exit and successful reaping confirms that fixture's cleanup. This witness is
**not** proof about arbitrary executables, descendants closing the witness early,
or escaped process groups. Production ownership requires further review.

Offline tests cover normal worker validation, crash, self-SIGKILL, stall,
initialization failure, an early-exiting transport leader with a descendant,
unrelated sentinel survival, setup failure, repeated close without late signals,
and bounded sticky static cleanup errors. Additional virtual-PID/FD fault probes
cover staged kqueue/pipe/fork acquisition, readiness select/read, registration,
gate write, rollback kill/wait, observation/select/read/reap and descriptor/kqueue
close errors. These injections do **not** fork real children or signal real IDs:
all process and descriptor operations in fault probes are mocked. Existing real
synthetic fixture tests remain separate; no injected failure abandons a child.
Operational failures are normalized to static `owned_cleanup_failed`, remain
sticky, and do not skip either resource-close attempt. As before, signal-time
ESRCH/EPERM alone is not fatal (Darwin may return EPERM for an exited group), but
cannot substitute for independent exit, EOF and reap confirmation. Reaping uses bounded
nonblocking waits, including after observation failure; no signal follows a reap
attempt. `finish` attempts the second owner in a `finally` block and requires
validation AND both parent cleanup confirmations AND normal worker status.
Go tests independently exercise inherited-pipe MCP exchange, bounds, invalid
configuration retaining caller stream ownership, initialization failure,
concurrent/repeated close, static sticky endpoint-close errors, and repeated
failed initialization with endpoint/goroutine checks. Injected Go close errors
still close the actual in-memory pipes, and leak probes retain independent test
cleanup ownership. An end-to-end inherited-FD Go worker is still deferred.

Verification: full component `go test -mod=readonly -race ./...` passed using the
existing `verification/computer-use-transport/.cache` Go caches with network and
toolchain downloads disabled. The complete offline `trial.py` passed, including
Swift compilation only, Go decoder tests/build, and Python ownership tests.
No real driver, native window, socket or capture was invoked.

Hard limits: parent SIGKILL cannot run cleanup; kernel-stuck processes may remain
unreaped after the bounded failure deadline. A real signal/reap/descriptor-close
failure can leave cleanup unconfirmed; closing is best effort, not a guarantee
that a failing OS close released its resource. A failed close becomes terminal
and never signals or reaps again. An observation failure stays sticky but still
allows one bounded close attempt. Constructor rollback attempts final signals,
bounded reap, and all acquired resource closes independently, but constructor
failure returns no retry handle and cannot guarantee cleanup if the kernel denies
signals or reaping. The fault probes establish control flow, not OS-failure
recovery or containment. It is the sole parent's **not reaping**, not kqueue by
itself, that reserves a PID. kqueue observation does not contain escaped
descendants. These limitations prohibit a general cleanup SLA or live
SDK acceptance claim. The original live path and its historical cleanup code
are unchanged and do not inherit this scaffold's stronger ordering guarantee.

## Inspected local contract

Installed `cua-driver --help` identifies version **0.59.1**. Its `mcp --help`
explicitly documents `--embedded` without `--direct` as requiring a private
service through `--socket` **instead of auto-launching the standalone app**.
The harness uses exactly `mcp --embedded --socket <explicit endpoint>` and
rechecks those help/version markers before opening the disposable window.
No bare `mcp`, `--direct`, `serve`, permission commands, or launch fallback exist.
Only help and static `describe start_session` / `describe get_window_state`
metadata were inspected during preparation; no live screenshot was requested.
No daemon status was needed and no installed socket was discovered or tested.

`describe start_session` says it is optional: an ordinary call can create a
named run. Accordingly this client initializes MCP, sends the initialized
notification, and makes exactly **one** `tools/call` for `get_window_state`,
with a UUID public session label. No explicit start/end session, revoke, stop,
retry, tools/list, document lookup or window enumeration is sent.

## Scope and bounds

- One native AppKit window containing a fixed synthetic marker, no documents.
  It reports its own `getpid()` and `NSWindow.windowNumber` (CGWindowID), not an
  enumerated target. Python requires the PID to equal its own child PID.
- No mouse or keyboard input, activation API, fullscreen, native credential
  access, cloud calls, permission requests, service configuration or signing.
  Showing a native window can still be visible/disruptive to a local user.
- Single window-only request: PNG + Markdown AX; image long edge 512 pixels,
  AX 64 nodes, depth 8, 2,000 ms; no output-file parameter, `since`, query,
  verbose, full output or foreground action. No retry even for startup races,
  incomplete trees, refusal, protocol mismatch or missing permissions.
- Shared total **8 MiB** of stdout reads across live help, window identity, MCP
  frames and decoder metadata. Stderr is redirected to the null device, never
  read, logged or forwarded. Writes/reads and JSON processing are subject to
  the live wall deadline. The Go input has an independent 8 MiB bound, image
  encoded bytes 2 MiB, 512x512 pixels and eight content blocks.
- The Go helper imports the existing component through the local `replace`.
  It calls `cua.DecodeWindowState` on the **CallToolResult**, not the RPC wrapper,
  accepts `ResultObservation` or `ResultPartial` with a nonnil observation,
  requires the exact PID/window target, both available modalities and the
  synthetic marker in `TreeMarkdown`. `elements_complete:false` is accepted
  when those checks pass; completeness is not a modality-availability check.
  It also fully decodes PNG in memory;
  the component alone only validates PNG headers. Only a boolean is emitted.
- Python prints fixed enum/boolean metadata only, including on error; never raw
  JSON, capture bytes, tree, diagnostics, identifiers, exception or traceback.
  No screenshot/tree/response is written to disk. Temporary build files contain
  executables only and are removed. Installed compiler caches may be used.
- Live timer starts before socket validation: **35 seconds**, then at most
  0.6 seconds per owned child (five maximum) of cleanup waits; nominal total
  under 39 seconds, below 45. Compilation is outside that live interval.
  Swift has a 34-second close timer and a process-level 35-second alarm.
  Every direct child (including offline compilers/tests) starts a new session
  (`start_new_session=True`). Cleanup sends TERM, then KILL if needed, only to
  those recorded owned process groups, including when the leader has exited;
  never to the daemon, a reported PID, or an unrelated process group. Each
  child gets at most two 0.3-second waits for reaping and group disappearance.
  Signal `EPERM` does not abort those waits: a Darwin Go child can deny the
  signal during exit, before it is reapable. Neither signal denial nor `ESRCH`
  counts as success; the leader must be reaped and its group absent. Persistent
  denial with a live group still fails after bounded TERM/KILL attempts.
  Cleanup attempts every owned group even after an error. Any cleanup failure
  prevents PASS and emits only the fixed failure metadata described below.
  SIGTERM takes the same exception/unwind cleanup path as the deadline; further
  SIGTERM is ignored during bounded cleanup. The window is destroyed by its
  owned process's termination.
  Socket validation checks absolute path, non-symlink final entry, socket type,
  same-user ownership and a one-second connect without sending application data.

## Important limitations / review blockers

This is a bounded client experiment, **not** proof of backend isolation. Socket
ownership/reachability and CLI documentation do not authenticate the peer,
exclude ancestor-path races, verify server configuration, guarantee daemon
permission behavior, or prove that the daemon never internally enumerates
windows while resolving an explicitly selected target. Parent review must
confirm the supplied endpoint is appropriate; the harness does not inspect
private credentials, daemon configuration or other clients to establish this.

The <=60-second release bound applies to **harness-owned processes and memory**:
normal completion/deadline/SIGTERM exits the decoder and client, drops Python references,
and terminates owned children. Core dumps are disabled. This is not cryptographic
zeroization, an OS swap/crash guarantee, or proof of shared-daemon payload/cache
expiry. A daemon may retain snapshots/session state beyond disconnect. No
`end_session` is sent because its effects on unrelated clients have not been
established. If approval requires daemon-wide <=60-second retention or proof of
no driver-side persistence, **do not run live** until that independent requirement
is resolved; this harness cannot provide it safely under the current scope.

Likewise existing daemon permissions and no-onboarding/no-recording behavior
must already be suitable. The harness cannot prevent server-side prompts or
logging with client flags without changing the server. It never repairs failures.
POSIX timers and bounded waits are best effort under OS scheduling; an unkillable
kernel process or a killed orchestrator cannot be given an absolute cleanup SLA.
Swift's independent alarm remains a backstop. A passing result establishes only
structural decode + synthetic text presence, not screenshot semantic inspection,
security acceptance, action authorization or production readiness.

## Offline verification

`trial.py` runs Python byte-budget/frame/socket rejection tests, compiles Swift
without executing it, runs Go positive synthetic PNG/tree and negative target,
marker, missing modalities, corrupt PNG, wrapper and oversize tests; accepts
partial observations with false completeness and both modalities; and builds
the decoder. Synthetic Python subprocess tests cover owned descendants, an
unrelated surviving process, TERM-to-KILL escalation, an exited child, fixed
cleanup-failure reporting that prevents PASS, SIGTERM/deadline cleanup, transient
signal denial during natural exit, and persistent denial that must fail closed.
These tests never execute AppKit, a driver, MCP, or a live capture. Go uses
`GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local GOWORK=off -mod=readonly`: no fetch or
toolchain download. Build diagnostics are suppressed; failures return only the fixed enum/boolean
metadata below. No persistent capture fixtures are used. There is no
live MCP compatibility or native/driver cleanup acceptance claim from these
offline synthetic tests. Descendants that deliberately escape the owned process
group cannot be contained by this mechanism; OS-level cleanup is best effort.

## Fixed failure diagnostics

Success output is unchanged: `offline_passed:true` and a boolean `live_passed`.
Failure exits 1 and emits exactly `trial_passed:false`, `stage`,
`capture_attempted`, and `cleanup`. No exception message, path, process/window or
session identifier, raw child output, response, or traceback is included.

- `stage` is one of `offline`, `socket`, `help`, `window`, `initialize`,
  `capture`, `decode`, `cleanup`. It identifies the active bounded step, not a
  diagnosis of native/backend behavior. `offline` includes compilation/tests;
  `initialize` includes MCP startup/initialization; `decode` includes response
  serialization and decoder validation. Temporary build teardown failures after
  otherwise successful work are also classified as `cleanup`.
- `capture_attempted` starts false and becomes true immediately **before** the
  single `tools/call` write, including a failed/partial write. It does not mean
  capture succeeded or even reached the server. No retry is added.
- `cleanup` describes harness-owned child-group cleanup: `not_started` before
  any scope cleanup, `confirmed` when all attempted scope cleanups completed,
  `failed` if any owned-group cleanup failed, or `unknown` if cleanup was
  interrupted before confirmation. `failed` is sticky across scopes. This is
  not a daemon/session retention or temporary-file deletion guarantee.
- A work failure retains its original stage even if cleanup also fails.
  `stage:cleanup` is used only when cleanup itself is the cause of failure.
  Cleanup still attempts every owned group after ordinary cleanup errors.

Before this diagnostic change, an offline injected `Refused` reproduced the
old gap: exit 1 with only `trial_passed:false`. Fake/mocked tests now cover every
work stage, pre-write capture attempts, cleanup-only failure versus preservation
of the original failure, interrupted cleanup, privacy sentinels and unchanged
success output. These tests make no live call. The historical attempts remain
recorded in `trial-status.md`; subsequent authorized probing isolated the cleanup
failure to a decoder signal/exit race and live verification passed after repair.
The earlier boolean-only failure cannot be retrospectively assigned a cause.

## Synthetic inherited-FD SDK integration (2026-11-28)

The default offline suite now includes `test_pipes`: it builds the fixed Go
fixture and executes **only fake programs**. The existing window helper is still
compiled, never executed in this mode. `--sdk-transport` remains refused; this is
not a live SDK transport option. No production package changes are involved.

The Python parent directly creates two independent `ownership.Owned` children:
its scripted fake peer and the exec'd Go worker. Anonymous OS pipes connect them;
FD 3 is worker input, FD 4 output, and FD 5 the cooperating ownership witness.
The worker accepts no executable/argument/target configuration, calls `NewPipes`,
and, after successful initialization, exactly one `ExecuteWindowObservation`
with synthetic PID 123/window 456, session `observation-trial`, and the decoder's
existing explicit observation/result bounds. Initialization/call are each bounded
at one second, worker context at two seconds, stream close at 200 ms. The parent
has a separate three-second deadline (150 ms in the deadline case), followed by
bounded owner cleanup. SDK Go code implements MCP; the Python fake only checks a
fixed request sequence and emits fixed synthetic replies, echoing SDK request IDs.

Validation is shared with the decoder: both modalities, synthetic marker, target,
component bounds, and full in-memory PNG decompression must pass. Worker success
also requires stream close. Parent success additionally requires zero worker exit
status **and both owners' cleanup**. NOTE_EXIT does not reap; final group signalling
precedes sole-parent reaping. Unused inherited descriptors are closed, including
other owners' witnesses. Output is static, stderr discarded, core dumps disabled
for these children, and payloads are never written to files. Executables alone
are built in a temporary directory.

Matrix: success; malformed initialization; malformed result; explicit MCP tool refusal; missing marker;
valid-header/truncated PNG; actual Go worker exit on initialization EOF; SIGKILL
of the exec'd Go worker after its initialize request; SIGSTOP-stalled Go worker;
peer call stall; and shorter parent deadline. Every case checks both owners'
cleanup/reaping, bounded duration, and unrelated sentinel survival. A separate
fault test verifies valid content cannot override reported cleanup failure.
Existing ownership fault-injection tests remain part of the default suite.

Exact offline reproduction from this directory (existing cache only):

```sh
export GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local GOWORK=off
export GOMODCACHE="$PWD/../computer-use-transport/.cache/gomod"
export GOCACHE="$PWD/../computer-use-transport/.cache/gobuild"
python3 -B -m unittest test_trial test_ownership test_ownership_failures test_pipes
go test -mod=readonly .
python3 -B trial.py
```

Observed: 26 Python tests passed; Go tests passed; default harness reported
`{"offline_passed": true, "live_passed": false}`. Fixture-only go.mod/go.sum now
record the cached SDK dependencies. An initial attempt with the host default
module cache failed offline (missing x/sys); the existing fixture cache succeeded
without downloads or installs.

Limitations: Darwin kqueue only (integration tests skip elsewhere); trusted
cooperating synthetic descendants/witness only, not containment of arbitrary
children or escaped process groups; no cleanup claim if the parent dies. This
proves neither live driver interoperability nor desktop observation, real endpoint
authorization, credential handling, or production supervision. Memory clearing is
best effort, not erasure of Go/Python/SDK copies, swap, or host crash artifacts.
