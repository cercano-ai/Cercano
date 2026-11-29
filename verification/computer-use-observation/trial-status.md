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
