# Phase 7 amendment: typed terminal-close wait timeout

The authenticated `/resume` characterization in `6945ddc6fd66` showed that a pending-close wait timeout and a generic observation RPC timeout both reached the CLI as a plain `DeadlineExceeded`. The amendment keeps the same code and message but adds optional `google.rpc.ErrorInfo` only when the destination's polling wait expires after an authenticated `PENDING` observation for the exact source owner and epoch:

- Domain: `ownership.cercano.ai`
- Reason: `TERMINAL_CLOSE_PENDING`
- Metadata: none

Cancellation remains untyped; observation RPC errors and old-peer compatibility handling are unchanged. The detail is not proof of the host's current state or authority to stop it, acquire ownership, or discover recovery. The CLI changes only the failed-reopen notice, matching the exact code, domain, and reason: “the previous host was still closing at the last check. Wait for it to finish, then retry reopening.” Missing or nonmatching details keep the generic notice.

## Verification

**Red:** With the new authenticated assertion and a disposable probe built using a Go overlay for `resume.go` from `6945ddc6fd66`, `TestReopenTerminalCloseDeadline/pending` failed on missing `ErrorInfo`; `generic-observation-deadline` passed. The positive assertion compares the entire wire status, including absence of metadata.

**Green:** Both normal and `-race` runs passed on Darwin (`-count=1`):

- Server `./internal/server`: `TestResumeTerminalCloseOverlap`, `TestResumeCloseObservationPolicy`, `TestObserveTerminalClose.*`, and `TestResumePreAuthTimeoutMatrix`. Covers typed wait expiry, untyped cancellation and observation deadline after pending, old-peer fallback, and refusal without journal or recovery discovery in the terminal-close wait failure paths.
- Server `./pkg/agentclient` and `./pkg/proto`: full package tests.
- Disposable `./cmd/cercano` test binary: `TestDevelopmentResumeTimeoutConfirmedContinuation` and `TestProductionResumeDuringTerminalDrain`; normal and race CLI runs used matching normal and race builds of the same probe.
- CLI `./internal/ui`: `TestReopenTerminalCloseDeadline`, `TestExplicitResume.*`, `TestResumeUsesSelectedDestinationRPC`, and `TestResumeLegacyOfferRequiresUpgrade`. The authenticated reopen test ran (not skipped): positive, plain deadline, wrong domain, wrong reason, and wrong code. It checks the exact authenticated source observation and keeps the current selection, client, conversation, and chat, with only a notice and no confirmation or follow-on command. The scripted source rejects unexpected control calls; no stop is requested.

Used cached modules with `GOPROXY=off`, `GOSUMDB=off`, and `GOTOOLCHAIN=local`, disabled credentials, and isolated home, temporary paths, worker roots, and probe binaries. Fixtures used local authenticated loopback endpoints and disposable stores; no live host operations. `git diff --check` passed.
