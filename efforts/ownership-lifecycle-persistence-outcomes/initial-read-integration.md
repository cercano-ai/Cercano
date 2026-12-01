# Owned initial reads and the compaction-refusal control

Starting revision: `34f721a05`. The Phase 1 probe (`121770cd7`) expected the injected read error in `JoinErr`, one unresolved exact-owner ticket with `CauseExecution`, and blocked resume for all four reads. On the starting source, the unmodified probe passed for compaction but failed for both recap reads: recap already separates a read error in `Err` from a successful join (`1a0552e55`). With the corrected release expectation and no production edits, recap/info and recap/turns passed; compaction/turns and compaction/state both failed with the injected read error joined with `retained sessions or work prevent transition`.

The Phase 4 refusal control (`8e0f7934f`) expected a failed foreground gate, one pending handoff, zero unknown writes and blocked resume. Closing before the append no longer exercises that condition: intentional quit skips new compaction (`44b2fe84a`), and the starting probe observed a nil gate and zero pending handoffs. Persisting before close reaches the fenced generator instead. The control still checks the saved reply, gate, counters and exact blocked owner.

The production change marks only the two failed initial store reads in the current compaction pass. Their execution errors and phase/mutation diagnostics survive; no new persistence failure is inferred from them. An independent reported write failure still blocks ticket completion. The integration probe holds the read across terminal close, checks the pending exact owner, joins the producer, waits for release/unlock, then tests fresh resume, stale append refusal and a fresh append.

## Local verification

Disposable SQLite and loopback only. From `source/server`:

```sh
pat='^(TestPhase1OwnedInitialRead|TestPhase4PostAppendRecapRefusal|TestOwnedRecapInitialReadRelease|TestOwnedInferenceOutcome|TestOwnedCancellationWaitsForCallback|TestCompactionInferenceAndSQLiteOutcomes)$'
go test ./internal/{compactiongen,hostsvc/persistence,server} -run "$pat" -count=1 -timeout=120s
go test -race ./internal/{compactiongen,hostsvc/persistence,server} -run "$pat" -count=3 -timeout=150s
```

Both passed, as did the full normal `compactiongen` and `hostsvc/persistence` packages. A normal focused run that also included `TestIntentionalQuitCancelsCompaction` failed in `active-provider`: the old owner remained owned before provider return. A read that has returned is not evidence that a stuck provider has joined. No change to that policy or test, no full server suite, no real provider or live operation, and no landing or deployment.
