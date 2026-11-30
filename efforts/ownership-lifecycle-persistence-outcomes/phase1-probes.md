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
| Acquisition during blocked source cleanup | **Overlap reproduced; the hypothesis that ordinary acquisition waits for source cleanup did not reproduce.** See the exact interleaving below. |
| Committed write with lost acknowledgement | **Genuine-uncertainty control passed.** The harness appends through real SQLite, injects a lost acknowledgement into the retained work's failure callback, and sees the committed turn from the destination connection without reconciling it. The old exact owner and unresolved ticket remain and resume is refused. The existing `TestCompactionTerminalDrainResume/partial-postcommit` also passed; its save wrapper commits before returning an error through the compaction producer itself. Neither test simulates a driver crash. |

## Fixture boundaries

`phase1_persistence_probes_test.go` reuses disposable `t.TempDir()` SQLite fixtures, separate source/destination connections, retained capability admission, and actual loopback lifecycle RPCs with test identity/authorization wiring. Channel barriers order read entry, producer completion, and cleanup; the lifecycle mutex synchronizes with cleanup finalization. The busy compaction case holds the real generator claim at a read barrier; its long debounce keeps the queued retry from executing before teardown rather than ordering the assertions by sleep. Read faults are injected at store-method entry, not inside SQLite. Encoding and scheduling use a prepared fixture and call the production persistence callback directly, without a real provider. No force recovery, live state, production edits, or installed-terminal/process qualification.

## Acquisition during blocked cleanup

`TestPhase1TerminalCloseResume/acquire-during-blocked-cleanup` extends the clean control with one change in ordering: the cleanup gate stays closed through B's resume and both write-fence checks.

1. A's terminal `LifecycleRelease` acknowledges while admitted persistence work is outstanding. The destination SQLite connection still reads `owned` at A's exact epoch. A appends the accepted turn and completes its work ticket.
2. A enters `Cleanup`, after durable release and OS unlock in `commitRelinquishLocked`. SQLite reads `released` at A's old epoch. A is no longer retained locally but still holds one host `PersistenceWork` ticket.
3. With A's cleanup gate still closed, B resumes via the ordinary `LifecycleResume` → `LifecycleAcquire` path, returns `Ready` and `CurrentOwner`, and has a durable `owned` row at B's returned epoch, distinct from A's. A's old capability cannot append; B's can. The cleanup callback has not returned, and A still has one pending, not unresolved, host persistence ticket.
4. The test opens the gate and joins finalization via A's lifecycle mutex. Cleanup returns and the host ticket drains; the durable row still names B at the same new epoch, and both expected turns are readable.

This shows that source-local teardown and destination acquisition can overlap **after unlock**. It does not show two live write capabilities, lost data, or a need for takeover. The hook is a blocked-then-successful callback; a separate passing `TestCoexistenceLifecycleUnresolvedCleanup` shows a cleanup **error** blocks source retirement even with an empty retained list, but does not attempt acquisition during or after that error. Neither test injects unlock failure, tests an installed cleanup hook's real side effects, or proves interprocess or same-host lifecycle ordering beyond this separate-lifecycle fixture.

### Parent verification and what the overlap contains today

Re-run by the parent from a clean `git archive` of `6b9d21b886f09481da711d28097281d939e7addc` (Go `go1.26.3 darwin/arm64`, `CERCANO_DISABLE_CREDENTIALS=1`): `go test ./internal/server -run '^(TestPhase1TerminalCloseResume|TestCoexistenceLifecycleUnresolvedCleanup)$' -count=1 -v` exited 0, including `acquire-during-blocked-cleanup`.

Static search of non-test Go under `source/server` found no assignment to `CoexistenceOptions.Cleanup`. The three production constructors (`cmd/cercano/dev_host.go:265`, `cmd/cercano/development_host_production.go:281`, `cmd/cercano/main.go:387`) do not set it, and the only non-test option mutations in `internal/server` set `CloseParticipation`, `Reload`, and `StageReload`. The hook is called from `coexistence.go:506` and `launch_receipt.go:183`. So in the builds these constructors produce, nothing runs between OS unlock and host-ticket completion; the blocked-cleanup window in the probe exists only because the test installs a hook. This is a source search, not a runtime trace of an installed host.

Decision recorded for Phase 6 (autonomous decision #2): acquisition stays gated by the durable row plus the OS ownership lock, unchanged. A reopen that finds the row already released acquires directly. A reopen that finds the source still owning and closing uses the close observation and bounded wait. Holding the OS lock until cleanup returns, or requiring an observation before acquiring any released row, were not chosen: the first changes release ordering that recovery depends on, the second makes routine reopen depend on a host that has usually exited. If a production `Cleanup` hook with side effects on shared state is ever installed, revisit this.

### Other audit hypotheses and controls

- A clean pending producer is not by itself a stuck persistence obligation: the clean control drains and permits resume. Conversely, lost acknowledgement after a real append and the partial post-commit compaction case still fence resume in their fixtures. These checks do not establish behavior on driver crash, commit/rollback failure, or multiple independent obligations.
- The hypothesis that compaction inference-only cancellation or provider failure leaves an unresolved persistence blocker did **not** reproduce in `TestCompactionTerminalDrainResume`; its partial-refusal case also completes without an uncertainty blocker. The separate partial-postcommit case retains one. These controls do not invalidate the reproduced initial-read blocker.
- A scheduling refusal did **not** leak a ticket in `TestOrdinaryRegenerationScheduleFailure`; the post-append assistant scheduling blocker is specific to the probed callback. A synchronous server request-path `CompactNow` false blocker was **not established**, distinct from the observed generator behavior above.
- The broader execution-versus-cleanup classification risk (including worker teardown and descendant joins), notification/write propagation, and startup/shutdown residuals in [producer-inventory.md](producer-inventory.md) remain untested by this increment. They are not negative reproductions or evidence of historical incidents.

## Close-observation wire limitation — stop before protocol-dependent work

The harness receives a successful release acknowledgement with `pending=false` while a clean producer is still outstanding and in the case that later becomes unresolved. `controlRelinquish` sets the reply's `Pending` from transfer, not from terminal drain state. `LifecycleList` exposes retained/open owners, not pending versus unresolved work; it calls `observeLaunchLocked`, which can publish a launch receipt as delivered. A released SQLite row is not complete teardown: the clean control observes it while cleanup still owns the host ticket. `LifecycleRetire` reserves retirement rather than observing a close, and the existing RPC/schema does not expose a non-mutating exact-close query with a legacy-absence discriminator. Do not infer any of these states from generic busy errors or from an absent retained owner.

**Protocol amendment for parent review, not implemented:** add a backward-compatible read-only observation bound to the exact source host, conversation, and ownership epoch of an already-started close. Explicitly distinguish pending clean drain, failed obligation (including post-commit cleanup failure), and completed release/unlock/cleanup. Distinguish no matching close on a supporting host from legacy/unsupported observation. Do not mutate launch state or grant recovery, stop, or acquisition authority; a complete result only allows attempting ordinary acquisition under existing conflict rules.

## Commands and exits

### Blocked-cleanup increment

Starting `HEAD`: `dd8f32464e83e9d532fe9dcad00838db9fc147e4`; Go `go1.26.3 darwin/arm64`. From `source/server` via `bash -lc` (`pipefail` enabled):

```sh
gofmt -w internal/server/phase1_persistence_probes_test.go
go version
pattern='^(TestPhase1.*|TestCoexistenceLifecycleUnresolvedCleanup|TestCompactionTerminalDrainResume|TestOrdinaryRegenerationScheduleFailure)$'
go test ./internal/server -run "$pattern" -count=1 -v
go test -race ./internal/server -run "$pattern" -count=10
```

All exited 0. Focused: `ok .../internal/server 1.163s`, including `acquire-during-blocked-cleanup`. Repeated race: `ok .../internal/server 41.779s`. Local logs: `/var/folders/9h/srsrfxw55fs2x54j3w7syc700000gn/T/cercano-phase1-cleanup.PmMeTS/{go-version,focused,race}.log`. The first tool launch with a relative `cwd` failed before execution; the repository-root login shell above ran both test commands. No full suites, builds, or installed-host tests were run for this increment.

### Prior Phase 1 probes

From repository root: `git rev-parse HEAD`, `git status --short`, and `git grep -n CompactNow -- source` (exit 0). `gofmt -w source/server/internal/server/phase1_persistence_probes_test.go` (exit 0).

From `source/server`:

```sh
go version
go test ./internal/server -run '^(TestPhase1|TestCompactionTerminalDrainResume|TestOrdinaryRegenerationScheduleFailure)' -count=1 -v
go test -race ./internal/server -run '^(TestPhase1|TestCompactionTerminalDrainResume|TestOrdinaryRegenerationScheduleFailure)' -count=10
```

All three exited 0 via `bash -lc`; the focused test passed in 1.166s and the repeated race run in 37.987s. The earlier `go test ./internal/server -run '^TestPhase1' -count=1` exited 1 on a stray literal `EOF` in the draft test, not a baseline runtime failure. Direct tool launch of the two Go test commands failed before execution resolving `/opt/homebrew/bin/go`; the login-shell runs above supersede those attempts. The final status, trailing-whitespace check on both new files, and `gofmt -l` check also exited 0. No full server/CLI suites or builds were run; no full-suite baseline result is claimed.
