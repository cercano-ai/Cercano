# Compaction: provider-independent release (red after 44b2fe84)

`TestIntentionalQuitCancelsCompaction/active-provider` holds A's successful but obsolete result behind a channel. After cancellation from pinned `ReleaseSession`, it requires ordinary `LifecycleResume` on B, a fresh epoch and a durable B checkpoint **before** opening that channel. It then joins A's scheduling path and compares the whole stored row. A separately blocked conversation must remain owned and uncanceled. `TestIntentionalShutdownStuckCompaction` requires `Shutdown` to finish after the provider observes cancellation but before the fixture lets it return. Cleanup opens the barriers even on failure.

From `source/server`, `go test -race ./internal/server -run 'TestIntentional(QuitCancelsCompaction|ShutdownStuckCompaction)$' -count=1` fails: durable release is not observed while A is stuck, and shutdown waits for inference. The late-overwrite assertion is **not reached**. The existing callback/uncertainty controls passed:

```
go test -race ./internal/compactiongen ./internal/hostsvc/persistence ./internal/server -run 'Test(Owned(InferenceOutcome|CancellationWaitsForCallback)|Compaction(InferenceAndSQLiteOutcomes|TerminalDrainResume)|PreparedSchedulingFinalCallbackShutdownJoin|IntentionalQuitSkipsLateCompaction)$' -count=1
```

## Stop at the provider boundary

`compactiongen` calls an arbitrary `SummarizeFunc` with the pass context. It is not a detached compute interface. In `loopcompact.BuildSummarizer` the production closure can acquire `BeginWork`, select live provider candidates, prepare a runtime, call `Process`, and report usage and dispatch history after return. In `cmd/cercano/main.go`, `BeginWork` is `enterpriseHost.Begin`: even standalone work counts toward preventing enterprise connection changes while work executes. A pinned bundle is not pinned permission: `enterprise.Manager.Authorize` checks current restrictions for each physical attempt. Moving this closure to a goroutine, stripping values, or releasing `finish` on cancellation is not isolation. Even moving only `Process` leaves a routed provider with a live execution context and possible physical-attempt failover. The test summarizer does not model those powers.

No production change: the current provider API does not guarantee that a still-running call has relinquished these capabilities. A safe split needs a provider boundary that acknowledges when no further physical attempts, callbacks, or host authority uses are possible, with only a private request and discardable result left outstanding. Cancellation and entry to writeback would then need a single ordering point: cancellation may abandon only that isolated computation; if writeback wins, join it and retain any independent uncertainty. Store epoch checks remain necessary but cannot substitute for joining an entered mutation. Do not infer recovery eligibility from provider cancellation or relax enterprise authorization to pass the fixture.

### Accepted scope, 2026-12-02: retain the wait for a running provider

The user accepted two known failures for this effort: `TestIntentionalQuitCancelsCompaction/active-provider` (reopen before provider return) and `TestIntentionalShutdownStuckCompaction` (shutdown before provider return). Keep both tests enabled and report their actual results. This exception does not cover queued compaction, cooperative cancellation, or any other failure. It changes neither Force Resume eligibility nor the review and landing requirements.

For this effort, intentional quit cancels the old provider call but does not release its authority until the call returns and its callbacks finish. A provider that ignores cancellation can therefore still block reopen. Isolating such a provider is separate work. The red stuck-provider probe above documents this limit; it is not a passing acceptance result. This decision does not waive the checks on entered writes or on any other outstanding work.

### Exact owned checkpoint evidence (disposable SQLite)

Reproduction before the fix: the commit hook called `tx.Commit()` successfully,
then returned “acknowledgement lost”. `SaveCompactionResult` returned the error
and unknown evidence. Seeing the expected summary was not proof of this write.

The owned generator now marks eligible consolidated summary objects with a
reserved JSON member containing conversation, host, source epoch and a random
128-bit attempt nonce in the checkpoint upsert itself. StructuredSummary readers
ignore unknown members; there is no migration or rewrite of historical rows.
After an uncertain SQLite save, one bounded (250 ms) check waits for the sole
writer connection slot and reads an independent, read-only, zero-busy-timeout
snapshot. Schema declaration, active owner, nonce-bearing JSON and all candidate
fields must match. Missing evidence or a validation error does not release the
blocker. Proof stops this pass, without retrying, and retains the caller error;
it is not evidence about usage writes, callbacks, or ticket completion.

Wiring inspection: `preparedProductionScheduling` uses `composeProductionScheduling`;
`installPreparedScheduling` passes `persistSvc.Store()` (the prepared agent's
validated `PersistentStore`) into the generator, then uses `ScheduleOwnedCompaction`
with retained admission and waits on `JoinErr`. The ordinary unowned save path is
unchanged. The terminal resume and persistence outcome fixtures also have wrappers
that report errors *outside* SQLite's save: these are deliberately not unwrapped
or treated as verified. This is not a stuck-provider release or restart reconciler.

Validation (from `source/server`, disposable fixtures):

- `go test -race ./internal/conversation ./internal/compactiongen ./internal/hostsvc/persistence ./internal/broker -count=1 -timeout=180s` passed. Includes commit-then-lost-ack through the concrete SQLite store and owned scheduler (one commit, no replay), including cancellation and a separately reported failed usage write/join. Controls include a prior identical candidate, changed epoch, changed candidate, missing row, invalid schema, unsupported JSON and a joined commit error.
- `go test ./internal/server -run '^TestCompactionTerminalDrainResume$' -count=1 -timeout=90s` passed, including the still-fenced postcommit wrapper. This terminal test is not the positive commit-hook fixture.

### Terminal integration for `1545cbf0dc03`

`TestVerifiedCheckpointTerminalResume` holds the acknowledgement after the real
SQLite commit, starts terminal release, then lets the prepared owned scheduler
finish. The clean case waits for A's retained entry to disappear, not merely
for the RPC or ticket to finish. B reads the saved checkpoint, resumes the same
12 turns under a new durable epoch, and an append through A's old binding fails.
The negative controls lose a separate `PersistTurn` acknowledgement on the
foreground ticket before scheduling or after the verifier joins. The extra turn
is durable in both cases, but completion is busy, A remains owned and B cannot
resume. Reading the rows is a test assertion, not a recovery mechanism.

Review: the fresh nonce is inserted in the candidate before the fenced upsert;
a prior byte-identical input gets a different nonce. Writer-slot checkout waits
for local transaction cleanup; it is **not** a lock across verification. A new
read-only transaction checks the declaration, exact candidate and active epoch
in one snapshot. Replacement before that snapshot defeats the match; replacement
after it does not negate the observed commit. This is evidence of one historical
write, not authority to write again or proof that nothing else is pending. No
verification defect was demonstrated and no production code changed.

Focused commands (from `source/server`, each passed on the working tree and on
a disposable export of `1545cbf0dc03` plus only the new test):

```sh
controls='^(TestVerifiedCheckpointTerminalResume|TestExactCompactionCheckpoint|TestCheckpointVerificationRefusals|TestOwnedVerifiedCheckpoint|TestCompactionTerminalDrainResume)$'
go test ./internal/conversation ./internal/server -run "$controls" -count=3 -timeout=120s
go test -race ./internal/conversation ./internal/server -run "$controls" -count=3 -timeout=120s
```

These are in-process prepared-server and storage controls with synthetic inference
and direct lifecycle handlers, not installed-client, authenticated transport,
task-write, stuck-provider, or crash-recovery qualification.
