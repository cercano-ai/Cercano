# Phase 6/7 CLI: pending terminal-close timeout

## Reproduction before any production change

`TestReopenTerminalCloseDeadline` runs `/resume <id>`, executes the returned CLI command, and reduces its result through `Model.Update`. The existing ordinary-close bridge supplies the real destination `LifecycleResume` handler, a disposable SQLite store and a durable source owner. A test-only, token-authenticated loopback peer stands in for the destination's read-only source observation; it checks the exact target and owner (host, conversation, epoch). This holds positive `PENDING` replies through the production preflight deadline without requiring an in-progress worker write in the CLI harness. It does not test how the source generates `PENDING` (see server `TestProductionResumeDuringTerminalDrain`). The comparison peer returns a plain observation deadline without ever replying `PENDING`.

Both paths produce the same complete CLI-visible gRPC status: `DeadlineExceeded`, message `context deadline exceeded`, no details. The pending case reached repeated exact observations and consumed the five-second server preflight; the generic comparison returned immediately. After `Model.Update`, both retain the original source selection, client, conversation and chat, append only the generic reopen failure, clear busy state, and produce no confirmation, termination prompt, or follow-on command.

## Why retry advice is blocked

`waitTerminalClose` in `source/server/internal/server/resume.go` remembers `PENDING` locally, but context expiration returns a plain status and an observation error passes through unchanged. `LifecycleResume` returns the refusal before publishing transfer participation. `reopenDevHostFrom` propagates the error and `applyDevHost` renders that error without replacing the current client or selection. No positive pending evidence from this attempt reaches CLI presentation. A separate later observation would not classify this attempt and the currently selected conversation need not be the requested conversation's owner.

Stopped at characterization. To advise “wait for the source close to finish, then retry `/resume <id>`” specifically for this timeout, the authenticated resume result would need to carry exact positive evidence for the attempted source epoch. No production, protocol, authorization, or recovery changes were made; a generic deadline remains generic.

## Focused verification

Passed on Darwin, both normal and `-race` (including a matching race-built server probe), with temporary HOME/XDG, `CERCANO_DISABLE_CREDENTIALS=1`, `GOPROXY=off`, `GOSUMDB=off`, `GOTOOLCHAIN=local`, and existing Go caches. Server test binary built with `go test [-race] -c -o "$probe" ./cmd/cercano` from `source/server`. CLI command from `source/clients/cli` (omit `-race` for normal):

```sh
CERCANO_RESUME_PROBE_BINARY="$probe" go test -race ./internal/ui \
  -run '^(TestReopenTerminalCloseDeadline|TestExplicitResume.*|TestResumeUsesSelectedDestinationRPC|TestResumeLegacyOfferRequiresUpgrade)$' \
  -count=1 -v
```

Both characterization subtests ran; the test skips without an explicit probe binary.
