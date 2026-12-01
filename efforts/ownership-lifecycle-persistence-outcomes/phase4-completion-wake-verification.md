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
