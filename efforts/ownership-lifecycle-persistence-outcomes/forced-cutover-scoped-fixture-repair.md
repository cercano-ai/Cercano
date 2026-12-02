# Scoped forced-cutover fixture repair

Applied the verified test-only repair from `task_0c622534c01613fb881f8687ad705d33` (`/tmp/g8986.QKasCY/proof.nww1P7`). The proof's diagnostic run showed that a sandbox-denied TCP dial could return gRPC `Unavailable` before a fence was installed, making the subsequent reconnect assertion appear to be an ownership failure.

`TestForcedCutoverScopedObligations` now uses two test-local `bufconn` gRPC endpoints. The real `LifecycleForceRelinquish` handler still validates the route and performs the real destination `LifecycleList` preflight, including the identity check. The test checks the exact owner's force fence before testing reconnect denial; if no fence exists, it reports the original force RPC error. The Acquire/Resume denials, closed admission, unchanged durable owner/epoch, destination acquisition denial, blocked-obligation status, and unknown-persistence precedence checks are unchanged. Other fixtures and production code are untouched.

## Offline verification

Ran in a temporary snapshot of `898698631` plus the repaired test, excluding the concurrent task's uncommitted changes. Used the proof's unchanged sandbox profile, isolated temporary home/XDG state, disabled credentials, and offline Go settings (`GOPROXY=off`, `GOSUMDB=off`, `GOVCS=*:off`). No live services were used.

| Focus | Normal | Race |
| --- | --- | --- |
| `TestForcedCutoverScopedObligations` and `TestResumeReconnectAdmission` (`-count=50` each) | PASS (2.315s) | PASS (23.770s) |
| `TestForcedCutoverTransfersStoppedAndExecutingSessions`, `TestForcedCutoverWorkerCancellationAccounting`, `TestForcedCutoverCancelsAdmittedForegroundAndWaitsForWriteback`, `TestResumeClaimClosedAdmission` (`-count=1`) | PASS (0.789s) | Initial run hit a sandbox-denied loopback dial in the unchanged TCP transfer fixture; unchanged rerun PASS (2.373s) |

Logs: `/tmp/g8986.QKasCY/forced-cutover-check.95YXPp/`. Formatting and `git diff --check` passed.
