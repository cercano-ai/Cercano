# Phase 4 completion-wake verification

Checked the existing ordinary-close, owned-wake, and prepared-reload tests before adding the dedicated `TestPhase4CompletionWakeSQLite` regression. The focused test uses disposable SQLite, a scripted inference provider through the production in-process runner, and a channel barrier at the acknowledgement result boundary. It does not advance broker tickets by hand.

- **Callback join:** While the acknowledgement callback is gated, the operation scope has an outstanding join and one unreported write, and ordinary release is busy. After the gate opens, known outcomes allow release; unknown outcomes leave a sealed scope with one unknown write and no outstanding join, and continue to block release.
- **Interrupted auto handling:** A pre-canceled acknowledgement never enters storage. After ordinary release, shutdown, and SQLite reopen, the assistant turn and the pending, wake-claimed notification survive. A fresh prepared owner reloads without an automatic inference call. The next human request handles the notification, a second request does not handle it again, and a SQLite trigger records exactly one durable acknowledgement. The selected existing `canceled` case additionally exercises cancellation during inference through `LifecycleRelease`.
- **Ambiguous acknowledgement:** A deferred foreign-key violation fails the SQLite commit with unknown evidence; a separate fault returns unknown evidence after a real SQLite commit. Reopen shows pending/claimed in the first case and no pending notification in the second. Both block release. Even after disposing the old fixture lock without releasing the durable owner, a fresh prepared server refuses acquisition and does not reach inference.

## Commands and limits

From `source/server`, passed five repetitions with the race detector in the execution worktree:

```sh
go test -race ./internal/server -run '^(TestPhase4CompletionWakeSQLite|TestRealCompletionOrdinaryClose)$/^(committed|pre-canceled|commit-failed|lost-response|canceled)$' -count=5 -timeout=45s
```

**Red baseline:** `go test ./internal/server -run '^TestRealCompletionOrdinaryClose$/^ack-write-failure$' -count=1 -timeout=15s` exits 1 at `real_completion_close_test.go:201`. The injected SQLite statement constraint leaves the notification pending and claimed; the test expects one unresolved write but observes zero. This is an expectation mismatch for that fault, distinct from the verified unknown-commit cases above. The earlier `ack-lost-response` ordinary-close subtest timed out; it is not counted as passing. The new `lost-response` case injects at the result interface used by the completion path.

These results are for the execution worktree, not a clean checkout of this checkpoint. The run included pre-existing uncommitted production changes, including `task_completion.go` (blob `3615105de366bd6048e7efff7313876d43df63d9`). No production fix, taskrun/storage edit, or plan/status edit is included in this checkpoint.

## Integration repair

Reproduced the three red cases individually on a detached snapshot of `5aa9f817c` with the pre-edit working changes. `failed-ack` timed out at the runner-entry wait (12s); `ack-lost-response` completed child dispatch but timed out waiting for follow-up inference (10s). Neither reached its intended ack. `ack-write-failure` did reach its SQLite trigger; the failed assertion conflated a required, known-unapplied write with an unknown write.

- **Registration:** The owned callback registers a scoped write before invoking claim or ack. Registration refusal is not a storage reply: the separate `TestScopedLegacyWake` refusal cases verify no result report and unchanged rows.
- **Claim:** The original ack decorators exposed the error/bool `TaskStore` projection but hid SQLite's typed claim. Under scoped accounting even `true,nil` then yields unknown evidence and no inference batch. The SQLite fixtures now forward the actual typed claim; they do not manufacture a commit from the legacy reply.
- **Ack:** The fixtures intercept the result method used by the scoped wake. `failed-ack` must signal entry and leave a claimed pending row; `ack-write-failure` must report the trigger error and retain one required write; `ack-lost-response` must report its injected error *after* SQLite confirms commit and retain one unknown write despite the cleared row. All three still block release. The legacy-only registered ack case checks that even a physically cleared row and nil error do not certify a scoped ack.

Focused normal and five repeated race runs passed in the execution worktree (not a clean-checkout claim). From `source/server`, run both `go test ./internal/server -run "$re" -count=1 -timeout=90s` and `go test -race ./internal/server -run "$re" -count=5 -timeout=180s` with:

```sh
re='^Test(ScopedLegacyWake|RealCompletionOrdinaryClose|PreparedOwnedCompletion.*|PreparedOwnedManagerCallback|Phase4CompletionWakeSQLite|NotificationAckHumanBoundary|ClaimedCompletionIsRecoveredAtHumanTurnBoundary|CompletionWake.*|TaskCompletionCallbackWakesAfterHumanTurnRelease|SupersededCompletion.*|CompletionAdmission.*|DisconnectedCompletionWaitsForReconnectedApproval)$'
```

No change to production legacy compatibility: a legacy-only backend that must authorize scoped completion work needs genuine typed evidence or a separately reviewed policy decision.
