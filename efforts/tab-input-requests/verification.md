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
