# Compaction: provider-independent release (red after 44b2fe84)

`TestIntentionalQuitCancelsCompaction/active-provider` holds A's successful but obsolete result behind a channel. After cancellation from pinned `ReleaseSession`, it requires ordinary `LifecycleResume` on B, a fresh epoch and a durable B checkpoint **before** opening that channel. It then joins A's scheduling path and compares the whole stored row. A separately blocked conversation must remain owned and uncanceled. `TestIntentionalShutdownStuckCompaction` requires `Shutdown` to finish after the provider observes cancellation but before the fixture lets it return. Cleanup opens the barriers even on failure.

From `source/server`, `go test -race ./internal/server -run 'TestIntentional(QuitCancelsCompaction|ShutdownStuckCompaction)$' -count=1` fails: durable release is not observed while A is stuck, and shutdown waits for inference. The late-overwrite assertion is **not reached**. The existing callback/uncertainty controls passed:

```
go test -race ./internal/compactiongen ./internal/hostsvc/persistence ./internal/server -run 'Test(Owned(InferenceOutcome|CancellationWaitsForCallback)|Compaction(InferenceAndSQLiteOutcomes|TerminalDrainResume)|PreparedSchedulingFinalCallbackShutdownJoin|IntentionalQuitSkipsLateCompaction)$' -count=1
```

## Stop at the provider boundary

`compactiongen` calls an arbitrary `SummarizeFunc` with the pass context. It is not a detached compute interface. In `loopcompact.BuildSummarizer` the production closure can acquire `BeginWork`, select live provider candidates, prepare a runtime, call `Process`, and report usage and dispatch history after return. In `cmd/cercano/main.go`, `BeginWork` is `enterpriseHost.Begin`: even standalone work counts toward preventing enterprise connection changes while work executes. A pinned bundle is not pinned permission: `enterprise.Manager.Authorize` checks current restrictions for each physical attempt. Moving this closure to a goroutine, stripping values, or releasing `finish` on cancellation is not isolation. Even moving only `Process` leaves a routed provider with a live execution context and possible physical-attempt failover. The test summarizer does not model those powers.

No production change: the current provider API does not guarantee that a still-running call has relinquished these capabilities. A safe split needs a provider boundary that acknowledges when no further physical attempts, callbacks, or host authority uses are possible, with only a private request and discardable result left outstanding. Cancellation and entry to writeback would then need a single ordering point: cancellation may abandon only that isolated computation; if writeback wins, join it and retain any independent uncertainty. Store epoch checks remain necessary but cannot substitute for joining an entered mutation. Do not infer recovery eligibility from provider cancellation or relax enterprise authorization to pass the fixture.
