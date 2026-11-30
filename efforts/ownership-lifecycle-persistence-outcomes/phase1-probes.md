# Phase 1 persistence and close/resume probes

Baseline: `d99c1120a7a56ae998bf554289e8004221ebb536`, Go `go1.26.3 darwin/arm64`. The tests assert **current behavior**: passing a false-blocker probe means the blocker reproduced, not that it was fixed. Only the test file and this report are in scope; pre-existing edits to `plan.md`, `verification.md`, and `lifecycle-baseline.md` were left alone.

| Probe | Classification and evidence |
|---|---|
| Owned recap: initial `Get` and `GetTurns` errors | **False blocker reproduced.** The injected error exits the initial read before inference or mutation. The production owned persistence adapter joins the producer with the original error and leaves one unresolved `CauseExecution` ticket for the exact old owner. Terminal close remains draining and loopback resume cannot become current. |
| Owned compaction: initial `GetTurns` and `GetCompaction` errors | **False blocker reproduced.** Same retained ticket and resume refusal; diagnostics report the corresponding read phase and `MutationNeverEntered`. |
| Synchronous `CompactNow`: busy, empty, turn/state read errors | **Generator behavior reproduced.** Busy returns `nil` while the first pass owns the claim and queues a legacy retry. Empty returns `nil` without a retry; each read error is returned and queues no retry. **Unsupported as a synchronous server request-path reproduction:** tracked call-site search found the agent's delegating method but no request handler calling it, and a legacy incremental regeneration goroutine that discards `CompactNow`'s error. These observations do not establish a synchronous RPC false blocker. |
| Assistant turn encoding | **False blocker reproduced at the persistence callback.** A synthetic invalid tool `json.RawMessage` returns a marshal error through `WriteFailure`, adds no turn, and leaves `CauseTurnEncoding` unresolved. Malformed provider payload reachability through an entire live inference turn was not established. |
| Post-append assistant scheduling | **Known-commit blocker reproduced.** A fenced recap generator refuses registration after the assistant turn is durably added through the prepared persistence bridge. `WriteFailure` reports cancellation and the parent ticket remains unresolved with `CauseScheduling`. This proves the turn's commit was not uncertain; it does not decide whether downstream work may be abandoned. The separate ordinary-regeneration scheduling-refusal control passes without leaking a ticket. |
| Clean terminal close and resume | **Control passed.** Loopback `LifecycleRelease` acknowledges while accepted work is still outstanding. The old exact durable owner/epoch persists until that work completes. At the cleanup barrier the row is already `released` at that same epoch, but a host persistence ticket still exists. After cleanup and finalization, loopback `LifecycleResume` reports host B/current; B's exact returned epoch matches the durable row and differs from A's (epochs are opaque IDs). A's old capability cannot append; B's can, and the destination reads the expected durable turns. |
| Committed write with lost acknowledgement | **Genuine-uncertainty control passed.** The harness appends through real SQLite, injects a lost acknowledgement into the retained work's failure callback, and sees the committed turn from the destination connection without reconciling it. The old exact owner and unresolved ticket remain and resume is refused. The existing `TestCompactionTerminalDrainResume/partial-postcommit` also passed; its save wrapper commits before returning an error through the compaction producer itself. Neither test simulates a driver crash. |

## Fixture boundaries

`phase1_persistence_probes_test.go` reuses disposable `t.TempDir()` SQLite fixtures, separate source/destination connections, retained capability admission, and actual loopback lifecycle RPCs with test identity/authorization wiring. Channel barriers order read entry, producer completion, and cleanup; the lifecycle mutex synchronizes with cleanup finalization. The busy compaction case holds the real generator claim at a read barrier; its long debounce keeps the queued retry from executing before teardown rather than ordering the assertions by sleep. Read faults are injected at store-method entry, not inside SQLite. Encoding and scheduling use a prepared fixture and call the production persistence callback directly, without a real provider. No force recovery, live state, production edits, or installed-terminal/process qualification.

## Close-observation wire limitation — stop before protocol-dependent work

The harness receives a successful release acknowledgement with `pending=false` while a clean producer is still outstanding and in the case that later becomes unresolved. `controlRelinquish` sets the reply's `Pending` from transfer, not from terminal drain state. `LifecycleList` exposes retained/open owners, not pending versus unresolved work; it calls `observeLaunchLocked`, which can publish a launch receipt as delivered. A released SQLite row is not complete teardown: the clean control observes it while cleanup still owns the host ticket. `LifecycleRetire` reserves retirement rather than observing a close, and the existing RPC/schema does not expose a non-mutating exact-close query with a legacy-absence discriminator. Do not infer any of these states from generic busy errors or from an absent retained owner.

**Protocol amendment for parent review, not implemented:** add a backward-compatible read-only observation bound to the exact source host, conversation, and ownership epoch of an already-started close. Explicitly distinguish pending clean drain, failed obligation (including post-commit cleanup failure), and completed release/unlock/cleanup. Distinguish no matching close on a supporting host from legacy/unsupported observation. Do not mutate launch state or grant recovery, stop, or acquisition authority; a complete result only allows attempting ordinary acquisition under existing conflict rules.

## Commands and exits

From repository root: `git rev-parse HEAD`, `git status --short`, and `git grep -n CompactNow -- source` (exit 0). `gofmt -w source/server/internal/server/phase1_persistence_probes_test.go` (exit 0).

From `source/server`:

```sh
go version
go test ./internal/server -run '^(TestPhase1|TestCompactionTerminalDrainResume|TestOrdinaryRegenerationScheduleFailure)' -count=1 -v
go test -race ./internal/server -run '^(TestPhase1|TestCompactionTerminalDrainResume|TestOrdinaryRegenerationScheduleFailure)' -count=10
```

All three exited 0 via `bash -lc`; the focused test passed in 1.166s and the repeated race run in 37.987s. The earlier `go test ./internal/server -run '^TestPhase1' -count=1` exited 1 on a stray literal `EOF` in the draft test, not a baseline runtime failure. Direct tool launch of the two Go test commands failed before execution resolving `/opt/homebrew/bin/go`; the login-shell runs above supersede those attempts. The final status, trailing-whitespace check on both new files, and `gofmt -l` check also exited 0. No full server/CLI suites or builds were run; no full-suite baseline result is claimed.
