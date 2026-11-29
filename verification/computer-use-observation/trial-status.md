# Trial status — 2026-11-28

The user approved one synthetic disposable-window observation, with no input actions, installation, permission changes, existing-document inspection, full-screen capture, or cloud image processing, and payload release within 60 seconds.

At preparation time, no window had been opened and no observation requested. Installed `cua-driver status` returned exit 0 and reported an existing daemon with tool calls open. This does not prove absence of driver-side payload persistence or establish daemon-wide retention.

Preparation produced an offline-first harness. Independent review reproduced an incorrect completeness gate: valid macOS responses marked `elements_complete:false` were rejected despite both modalities being available. The harness now accepts partial structural results only with exact target, both modalities, synthetic marker, and a fully decodable bounded PNG. It does not claim complete accessibility coverage.

Owned subprocesses use separate process groups; bounded cleanup failures prevent a passing result. Synthetic tests cover cleanup, signal handling, invalid observations, and valid partial observations. Parent command `python3 -B verification/computer-use-observation/trial.py` passed with exit 0 in 2.823 seconds, reporting `offline_passed:true, live_passed:false`. No live native window, capture, credential, or permission API was exercised by that command.

The existing approval did not explicitly distinguish harness-owned buffers from the shared driver's caches/recording. The harness can bound its own process memory lifetime, but cannot enforce the same bound on an already-running shared daemon. A public-source investigation did not produce a completed report before cancellation was requested; it adds no verified safety conclusion.

Preparation was blocked pending clarification of the retention boundary. The user subsequently answered “yes, proceed” to the explicit harness-only 60-second release guarantee with Cua-side retention unverified. No daemon configuration changes or restart were authorized.

## Approved attempt

Executed once from the feature worktree:

```sh
python3 -B verification/computer-use-observation/trial.py --run-approved --socket /Users/bryancostanich/Library/Caches/cua-driver/cua-driver.sock
```

The command exited 1 after 4.075 seconds, emitting only `{"trial_passed":false}`. No raw capture, accessibility text, or child diagnostic output was returned to the conversation. No retry was performed.

This result does not distinguish offline preparation failure, endpoint/help validation, window startup, MCP initialization, capture, decoding, or cleanup failure. It therefore establishes neither successful capture nor that no capture occurred. Cleanup is attempted by the harness's bounded scopes, but this single boolean failure does not confirm its outcome. The parent harness process exited; shared-daemon retention remains unverified as explicitly accepted for this attempt.

Live interoperability remains unproven. Fixed, non-sensitive stage, capture-attempt, and cleanup diagnostics were subsequently added and tested offline. The child reported 12 Python tests passing; parent reran the default offline harness with exit 0 in 2.680 seconds (`offline_passed:true, live_passed:false`). This does not retrospectively identify the failed live stage. Another live attempt requires separate authorization. Do not infer an underlying Cua or decoder defect from this result alone.


## Cleanup failure investigation and authorized verification

The parent subsequently reported exit 1 in 3.725 seconds with
`trial_passed:false, stage:cleanup, capture_attempted:true, cleanup:failed`.
The user authorized necessary bounded synthetic-window diagnostic retries,
without changing the no-input/no-install/no-permission-change/no-daemon-change
or no-payload-persistence constraints.

Evidence gathered on 2026-11-28, before changing cleanup:

- A minimal Python child that reads stdin to EOF, prints a fixed line and exits
  cleaned up successfully (0.099 seconds). Closing an already-closed stdin was
  not sufficient to reproduce the failure.
- One authorized live diagnostic run exited 1 in 3.790 seconds with the same
  cleanup-only failure. A temporary in-memory wrapper around `stop` emitted
  only fixed role/boolean metadata: **decoder** failed, leader not yet reaped,
  group present, stdin and stdout both closed. No other child cleanup failed.
- A smaller, capture-free probe built the existing Go decoder offline, sent
  only synthetic `{}` with target integers `1,1`, and read its fixed boolean
  result. The original `stop` reproduced `PermissionError` / errno 1 at
  `os.killpg(..., SIGTERM)`, before its wait loop. This is an exit-handling
  failure, not evidence of a descendant zombie or pipe-close failure.
- Three further synthetic decoder runs each observed signal permission denial,
  then successfully reaped the child within 0.3 seconds and confirmed its group
  absent. No native window, driver or capture was used for these probes.
  The exact Darwin kernel reason for transient EPERM was not established;
  the observed signal/exit ordering is sufficient to reproduce the bug.

Minimal repair: treat signal `PermissionError` like `ProcessLookupError` only
for proceeding to the existing bounded reaping/group-disappearance checks.
Do not treat it as cleanup success. Retain TERM then KILL, two 0.3-second waits,
owned-group targeting and failure if either the leader or group remains.
No per-capture retry, signal permission workaround, or daemon change was added.
No permanent extra failure fields were needed after isolation by fixed-metadata
probes. Deterministic regressions cover transient denial followed by natural
exit and persistent denial that still attempts KILL and fails closed.

Checks after repair:

- Actual Go decoder synthetic EOF/result/cleanup probe: **3/3 passed**, exit 0
  in 0.417 seconds; each leader reaped and each group absent.
- `python3 -B verification/computer-use-observation/trial.py`: exit 0 in
  **3.279 seconds**, `offline_passed:true, live_passed:false`. This includes
  Swift compilation, Python tests, offline Go tests and decoder build with
  dependency/toolchain downloads disabled.
- `python3 -B -m unittest test_trial` from this directory: **14 tests passed**
  in 2.172 seconds (command wall time 2.238 seconds).
- `python3 -B verification/computer-use-observation/trial.py --run-approved
  --socket /Users/bryancostanich/Library/Caches/cua-driver/cua-driver.sock`:
  exit 0 in **4.159 seconds**, `offline_passed:true, live_passed:true`.
  This was one post-fix live invocation, with exactly one capture request and
  confirmed cleanup; the earlier diagnostic invocation also made at most one
  capture request. There is no automatic per-capture retry.

The live pass establishes bounded structural decoding, available PNG/tree,
synthetic marker presence, exact target match and harness-owned cleanup only.
It is not screenshot semantic inspection, complete AX coverage, backend
isolation/security acceptance or proof of daemon-side retention/deletion.
The earlier boolean-only failure remains retrospectively unclassified. No raw
capture/tree/response was persisted or logged by these probes. No arbitrary
input, installation, ACL/permission change, daemon stop/reconfiguration or cloud
image processing was performed. No commit, push or landing was performed.

### Synthetic inherited-FD integration

`test_pipes.py` now exercises parent-owned OS pipes into a fixed Go worker using
`mcpstdio.NewPipes` and one synthetic observation call. Full PNG/marker validation
and independent peer/worker cleanup are both necessary. See README's
“Synthetic inherited-FD SDK integration” for the exact offline commands, ten-case
matrix, cache requirement, and limitations. The default harness includes these
tests; the live SDK path is still disabled. This supersedes earlier statements
that the ownership scaffold has no end-to-end Go pipe-worker integration, not
any live-readiness or parent-death limitations.
