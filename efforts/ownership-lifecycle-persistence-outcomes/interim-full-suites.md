# Interim suite comparison (not a landing gate)

The comparison task ran `go test -json ./... -count=1` sequentially in `source/server` and `source/clients/cli` on an archive of `e02f4e3933c3c665466d6a19f86422d62244b4ba`, Darwin/arm64, Go 1.26.3. Full commands, sandbox settings, JSON and exit files: `/tmp/cercano-lci.2t0foo/logs/`. It used disposable state, disabled credentials and offline Go resolution. The sandbox permits fixture loopback; it is not a separate network namespace.

CLI: exit 0 (5 skips). Server: exit 1 (11 failing packages, 45 failed test/subtest events, 51 skips). All 37 failing test/subtest IDs from the isolated `d99c1120a7a5` baseline recurred; matching IDs alone do not attribute causes. Additional observations:

- `internal/mcp` failed to build because `mockAgentClient` lacked `ObserveTerminalClose`.
- An `internal/ollamacatalog` manifest fixture selected a port denied by this run's sandbox. This does not demonstrate a product failure.
- The active-provider quit and stuck-provider shutdown tests remained red. A provider ignoring cancellation has not joined. Do not report safe reopen before it returns.
- Four additional `TestProcessCloseInstalledCallbacks` ledger subcases timed out in the disposable host. The full-suite output alone does not isolate the failing step.
- The CLI's ordinary-close journey skipped without its companion binary; its separate explicit-bridge result is recorded in `phase7-diagnostic-verification.md`.

At subsequent test-only checkpoint `3df568723c67`, `TestResumeCompetingTerminalCloseWaiters` passed 20 normal and 5 race repetitions using test-owned loopback peers and SQLite. Both waiters observed the same pending close; the losing acquirer did not report readiness. Canceling one waiter did not cancel the close. Reacquisition by the original host at a fresh epoch was not displaced using the old close evidence. The test orders acquisition after both waiters park; it is not a simultaneous kernel-lock race. Neither this check nor the earlier full suites qualify subsequent production changes.
