# Input-request acceptance report

`TestInputRequestAcceptanceWithRealTools` uses two independent gRPC clients for human turns and attachments. A controlled model fixture calls the real tools: a detached task posts a question and reaches its next model step without an answer, then the main chat opens a second request. The task finishes before either answer. An unrelated human turn cannot close the first request using a quote absent from that message. One reply closes only the first request; a reconnect sees the remaining request; a reply from the second client closes it on both attachments. The child attachment has no input requests. No external model or provider is needed.

The CLI tests cover the other side of the contract: one main-chat notice per request ID, no notice in the child tab, replies routed to main even while viewing a child, and the pulse stopping only after the last request closes (or pausing while main has focus).

## Test runs

- From `source/server`: `go test ./internal/server ./internal/agenttools ./internal/agent ./internal/worker` and `go test -race ./internal/server -run 'Test.*(InputRequest|Permission)' -count=5` passed, including cold restart and concurrent attachment coverage.
- From `source/clients/cli`: `go test ./internal/ui` and `go test -race ./internal/ui -run 'Test.*(InputRequest|ChatTab)' -count=3` passed.

## Terminal check: default theme only

Built `./internal/ui` with `go test -c` and ran `TestInputRequestTerminalHarness` with `CERCANO_INPUT_REQUEST_TERMINAL_CHECK=1` in an isolated `tmux -L <socket> -f /dev/null` session. The pane reported 88 columns by 25 rows. Used `2`, `1`, and `2` to select the child, focus main, and return to the child. Captured eight styled frames per state with `capture-pane -p -e`.

- With the child selected, the background alternated between indexed colors 22 and 58 across the padded ` main ` label while its foreground stayed at 215. The label remained legible against both sampled backgrounds in the default palette.
- With main selected, its normal reverse-video focus style stayed identical across the captures. Returning to the child resumed the background pulse without dismissing the outstanding question.
- All 24 captures showed the same plain tab row, `│ main │ release tests ✕ │`. The labels started at columns 3 and 10 (one-based); neither width nor the child error marker changed. The harness exited with status 0.

This check did not cover other themes or terminal color configurations.

## Structured decisions: main chat and reconnect

| Source | When it is actionable | Who can answer; when it closes |
|---|---|---|
| Tool permission (including scoped/background work) | `server.go` publishes the structured request after the permission waiter registers. The containing chat receives the control, tool arguments and disclosure; the decision retains the originating conversation and tool-use ID. | Existing allow/deny RPCs and broker checks, including existing persistence and redirect rules. Exiting the wait, including cancellation, removes the request. |
| Sign-in challenge | `authentication_gate.go` publishes the challenge while its conversation/request waiter is registered. A fresh attachment includes the profile and permitted fallback details. | Credential-service login completion, or the existing cancel/fallback decision. Routing, retry safety and single-use checks remain server-side. Wait exit removes the gate. |
| Task-budget review | A child reaching its allowance pauses for its **immediate parent**, not the human. `taskrun/budget_review.go` explicitly says not to ask the human. | Scoped `budget_decide` and the host ledger retain the decision and ceiling; denial/termination is task state. No human approval control or new grant. |
| Optional rollover, takeover, local `/tool` and prose | Rollover is an optional offer, takeover is connection admission, and a locally initiated tool confirmation is not a registered agent waiter. They retain their own UI paths. `ask_user` is a nonblocking question. | No synthetic waiter for these paths. Prose operations can close only a prose-kind request, never a permission. |

The snapshot is process-local display state, not a grant or persisted transcript. It restores a live control even if a previous answer never reached the server. Explicit close removes only the matching control and suppresses a delayed stream copy. A replacement snapshot removes missing controls. No timer or new decision authority was added.

**Red-to-green evidence.** Before the fixes the sign-in snapshot lacked its authentication payload; an unrelated close could remove a stream-delivered decision before its open arrived; reconnect could suppress a still-open decision after local dismissal. Regression cases: `TestAuthenticationSnapshotAnswersLiveWaiter`, `TestInputDecisionCloseBeatsDelayedStream`, `TestReconnectRestoresUnacknowledgedDecision`. `TestStructuredSnapshotMainChat` checks main-only interaction, queueing and disclosure. `TestPermissionDecisionFromFreshAttachment` denies a real waiter using the attachment alone and checks closure and single use. `TestInputRequestAcceptanceColdRestart` uses fresh test server instances, not a live service restart. `TestProseClosureUsesCurrentHumanTurnAndOwningChat` rejects a permission ID even with a valid human reply.

Final runs (all passed; no live restart):

- `source/server`: `go test -count=1 ./internal/server ./internal/taskrun ./pkg/agentclient`
- `source/server`: `go test -race -count=1 ./internal/server ./internal/taskrun ./pkg/agentclient -run 'InputRequest|PermissionDecisionFromFresh|AuthenticationSnapshot|BudgetReview|ProseClosure'`
- `source/clients/cli`: `go test -count=1 ./internal/ui`
- `source/clients/cli`: `go test -race -count=1 ./internal/ui -run 'StructuredSnapshot|InputDecision|ReconnectRestores|PermissionDecision|AuthenticationReconnect'`
