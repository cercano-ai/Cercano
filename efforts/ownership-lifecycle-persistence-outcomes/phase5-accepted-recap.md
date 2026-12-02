# Phase 5 slice: installed, accepted recap and title

Base: `1f3143b87661074840f7da7c57cb430599b9a8bc`. Scope: the accepted job behind installed `ScheduleRecapContext`, not compaction or refusal policy.

The scheduler admits the exact prepared owner before debounce. The admitted ticket's operation scope holds a join across synchronous inference, store calls and their final callbacks. Recap and title each register a required write before entering storage. Each records only its own result. Missing storage evidence is unknown, not inferred from a cancellation, a nil error or the success of another write. Void callback reports belong to this job: the first error gates dependent publication, but each report represents a separate obligation. Neither callback reporting nor finalization sets the legacy ticket latch. The direct legacy owned bridge remains separate. No new retry or authority is granted.

## Reproduction and checks

From the workspace root (shell brace expansion). `.recap-check/run` is the workspace-local wrapper for `go` in `source/server`: clean environment, isolated home/temp/build cache, cached modules only, local toolchain, proxy/sumdb/VCS off, credentials disabled, macOS sandbox denying nonlocal networking and SecurityServer lookup.

```
# Red: new installed-path fixture, before production edits
.recap-check/run test -race -count=1 ./internal/server -run '^TestPhase5InstalledAcceptedRecap$/two-unknown$'
# Green: affected server cases, including all four installed-path controls
.recap-check/run test -race -count=1 ./internal/server -run 'Recap|PreparedScheduling|PreparedAuxiliaryJoin|PreparedAncillaryThreeCombinedCancellations'
.recap-check/run test -race -count=1 ./internal/{broker,conversation,recap,hostsvc/persistence,compactiongen}
```

Red reached the scoped count assertion: one exact-owner legacy ticket, unresolved for `turn_write_failed`, unsealed, zero scoped unknowns. The fixture commits the recap, enters and commits the guarded title update, then appends and reports the independent callback loss **before** requesting close. It holds the final title response across close and returns the injected unknown after unblocking. Reporting during earlier inference would instead suppress title publication. SQLite readback establishes that the mutations occurred; it does not supply acknowledgment to the producer.

Green: both commands passed. Title-only and callback-only each retained one unknown; the combined case retained two on one sealed old-owner ticket and refused ordinary resume. With acknowledged writes, close retained ownership through the callback, then cleanup and durable release completed; ordinary resume obtained a fresh epoch, rejected the stale capability and admitted a fresh-owner append.

Limits: disposable SQLite, in-process installed scheduler, stub inference and injected response loss; not a crash, live provider, external client, or full worker/server qualification. The join assumes synchronous provider/callback return, not detached unregistered work. No reconciliation of unknown writes, replay, compaction change, or Phase 5 completion claim.
