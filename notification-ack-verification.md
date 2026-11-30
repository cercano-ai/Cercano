# Notification acknowledgement release — investigation record

Worktree: `Cercano-notification-ack-release`, branch `fix/notification-ack-release`, baseline main `5f65f167`.
Root inspected without modifications; existing root changes left alone. AGENTS, systematic-debugging and verification-strategy protocols read. Incident report read; no historical root cause attributed. No live host or database operations.

## Task record: reproduction in progress

Added `ack-pre-canceled` to existing real SQLite `TestRealCompletionOrdinaryClose` harness. Production child dispatch, task terminal save, completion callback, wake accounting, persisted followup and LifecycleRelease run. Test-only acknowledgement adapter cancels a derived context immediately before calling real SQLite HandleTaskNotification. Adapter retains DispatchEventStore to avoid hiding unrelated evidence persistence.

Prediction: canceled context reaching acknowledgement before mutation will be treated as mutation uncertainty and retain the completion ticket, although pending notification remains durable.

Command (cwd source/server):

```sh
go test ./internal/server -run '^TestRealCompletionOrdinaryClose/ack-pre-canceled$' -count=1
```

Final reproduction run: FAIL (2026-11-29 19:17:55 local), `unexpected SQL/write failure: context canceled`. Child status completed, followup persisted, notification_pending=true, wake_claimed=true. Closure closed/draining; one unresolved conversation PersistenceWork ticket, CauseNotificationWrite, phase/mutation unknown; host closure ticket not unresolved. Raw disposable fixture output retained untracked in `notification-ack-red.log`.

Two initial harness attempts were not valid target reproductions: installing adapter early without DispatchEventStore hid dispatch evidence support; installing late missed a previously captured TaskStore. Current adapter installed before launch and forwards that interface.

No production fix yet. Need inspect storage transaction boundary to prove exact pre-mutation refusal and define narrow proof; cannot exempt context.Canceled generally. Current test fails before fresh-owner resume assertions. Still required: explicit acknowledgement-phase barriers, during-operation and lost-response uncertainty, duplicate/stale ownership, privacy-safe ticket attribution, integrated green resume, focused/race/broader suites/build, conventional checkpoints. No green claims yet.

## Implemented follow-up (2026-11-29)

The earlier reproduction and red log above are preserved. Inspection confirmed
`HandleTaskNotification -> execResolvedTarget -> beginOwned`: the old entry path
returned cancellation without a mutation proof. The fix checks `ctx.Err()` at
SQLite `HandleTaskNotification` entry, before calling any transaction/mutation
helper, and returns `NotificationWriteRefused`, following the existing turn and
compaction refusal convention. It does **not** classify errors returned by
`beginOwned` as safe. Cancellation arriving after the entry check stays conservative.

Both automatic and human-boundary acknowledgement callers exempt only the exact
proof type (not `errors.Is`/`errors.As`). Durable pending/claimed evidence remains;
no ticket is manually completed and no old failure is cleared. The proof does
not attest to ownership validity or authorize any write. Existing ownership and
row fences remain on every entered write. Unknown errors, wrapped/joined proofs,
statement/commit errors, and lost acknowledgement remain blockers.

Acknowledgement failures now record `notification_ack` phase, mutation class,
and a strictly validated generated task-ID hex suffix in the existing auxiliary
operation field before generic reporting. Original ticket ID and owner are
retained and asserted. No raw errors, task content, or credentials are added to
diagnostics; the former raw-error acknowledgement log was removed.

### Verification executed in this follow-up

Commands below use `source/server` in this isolated worktree. The first green
log predates this continuation; the combined integration, race, package tests
and build were rerun in this continuation.

- Existing red evidence: `notification-ack-red.log`, prior run failed with one
  unresolved notification-write ticket despite persisted completion/followup.
  This follow-up read that evidence; it did not rerun the pre-fix revision.
- `go test ./internal/server -run '^TestRealCompletionOrdinaryClose/ack-pre-canceled$' -count=1`
  — prior PASS, 1.317s (`notification-ack-green.log`, read and preserved).
- `go test ./internal/server -run '^(TestNotificationAckHumanBoundary|TestRealCompletionOrdinaryClose)$' -count=1`
  — PASS, 3.555s (`notification-ack-integration.log`).
- `go test -race ./internal/server -run '^(TestNotificationAckHumanBoundary|TestRealCompletionOrdinaryClose)$' -count=1`
  — PASS, 9.629s initially; final rerun with original-ticket ID assertion
  PASS, 9.781s (`notification-ack-race.log`).
- `go test ./internal/conversation ./internal/broker ./internal/hostsvc/persistence ./internal/server -count=1`
  — PASS: 7.329s, 2.123s, 3.190s, 53.848s respectively
  (`notification-ack-packages.log`).
- `go build -o bin/cercano ./cmd/cercano/` — PASS, exit 0
  (`notification-ack-build.log`, empty successful output).

The integrated test uses real SQLite, production child completion and followup,
terminal lifecycle release, and fresh-host ordinary resume. Pre-canceled ack
leaves claimed/pending notification durable without unresolved callback work;
resume does not schedule inference. Later human handling acknowledges once.
Controls cover actual SQL-trigger failure, successful committed acknowledgement
followed by an injected lost response, unknown cancellation, joined independent
failure, duplicate acknowledgement, and stale old-owner acknowledgement after
transfer. DispatchEventStore forwarding is retained. A separate human-boundary
caller test covers exact vs wrapped/joined refusal and retention of earlier
uncertainty. Integrated controls assert safe attribution on the original ticket.

Limits: no full `go test ./...`, no full-package race suite, no live deployment,
no driver-level commit fault injection or deterministic mid-statement cancellation.
Lost-response injection occurs after a real successful storage commit. The entry
check deliberately does not release cancellation first observed later inside
transaction setup. This is not historical-incident attribution. No root checkout,
other worktree, live database/config/process, landing, or push was modified.
