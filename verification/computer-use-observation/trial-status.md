# Trial status — 2026-11-28

The user approved one synthetic disposable-window observation, with no input actions, installation, permission changes, existing-document inspection, full-screen capture, or cloud image processing, and payload release within 60 seconds.

No window was opened and no observation was requested. Installed `cua-driver status` returned exit 0 and reported an existing daemon with tool calls open. This does not prove absence of driver-side payload persistence or establish daemon-wide retention.

Preparation produced an offline-first harness. Independent review reproduced an incorrect completeness gate: valid macOS responses marked `elements_complete:false` were rejected despite both modalities being available. The harness now accepts partial structural results only with exact target, both modalities, synthetic marker, and a fully decodable bounded PNG. It does not claim complete accessibility coverage.

Owned subprocesses use separate process groups; bounded cleanup failures prevent a passing result. Synthetic tests cover cleanup, signal handling, invalid observations, and valid partial observations. Parent command `python3 -B verification/computer-use-observation/trial.py` passed with exit 0 in 2.823 seconds, reporting `offline_passed:true, live_passed:false`. No live native window, capture, credential, or permission API was exercised by that command.

The existing approval did not explicitly distinguish harness-owned buffers from the shared driver's caches/recording. The harness can bound its own process memory lifetime, but cannot enforce the same bound on an already-running shared daemon. A public-source investigation did not produce a completed report before cancellation was requested; it adds no verified safety conclusion.

Live execution is blocked until either shared-daemon retention/no-persistence behavior is established, or the user explicitly accepts that the 60-second release commitment applies only to harness-owned buffers for this synthetic-window trial, with driver-side retention unverified. No daemon configuration changes or restart are authorized by the existing trial approval.
