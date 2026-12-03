# Execution evidence

## Starting point

- Sibling worktree: `Cercano-ownership-lifecycle-outcomes`, feature branch `feat/ownership-lifecycle-outcomes`, created from local `main` at `dd2d129a`. Setup task reported clean feature status before plan tracking began.
- Original-checkout inspection reported 4,969 status rows (all 200 displayed rows untracked); this is not a classification of the undisplayed rows. No original-checkout cleanup requested or performed.
- Read `AGENTS.md`, approved spec and plan, and executing-plans, verification-strategy and autonomous-run protocols. Setup used tool-based Git inspection/creation, not shell test commands. No live host/database or release qualification in this step.

## Protocol design gate at dd2d129a

Static audit, not a runtime reproduction. In source/server/internal/server/coexistence.go:429–467 synchronous close and asynchronous drain registration can both succeed. lifecycle_controls.go:266–280 sets Pending from transfer, false for both terminal cases. CheckRetainedSession cannot separate closed admission with ordinary work from closed admission with unresolved writes, or a released row with failed cleanup from a completed teardown (coexistence_identity.go:50–79; coexistence.go:484–512). LifecycleList can mark launch delivered (launch_receipt.go:24–55). No tests or production edits performed. Stop for amendment: authenticated read-only observation for an exact source/conversation/epoch; distinguish clean drain, blocked obligation, confirmed complete teardown, and no evidence. Unsupported peers, unavailable results and timeouts prove neither completion nor permission to terminate.

Execution resumed on the user's instruction following presentation of the amendment. Phase 6 will use additive `ObserveTerminalClose` rather than changing the meaning of `LifecycleRelease`. Observe only the authenticated source, conversation and epoch. Distinguish pending clean drain, blocked obligation, complete teardown, and no close evidence; legacy Unimplemented is unsupported, not evidence of completion. A completed observation permits only the ordinary acquisition attempt, not ownership, readiness or source termination. No new durable schema is authorized.

## Phase 1 checkpoint review

- The checkpoint instruction confirms the wire amendment gate above. This checkpoint does not implement the RPC or change the wire contract.
- Compared `dd2d129a` with `d99c1120a7a56ae998bf554289e8004221ebb536`: only the effort plan and verification notes differ. Checked the producer inventory against the tracked source, including the 13 direct non-test broker admission calls. The inventory records source coverage and explicitly lists unproven delegates and mutation paths.
- From `source/server`, `CERCANO_DISABLE_CREDENTIALS=1 GOENV=off GOWORK=off GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off go test ./internal/server -run '^(TestPhase1|TestCompactionTerminalDrainResume|TestOrdinaryRegenerationScheduleFailure)' -count=1 -v` exited 0. All four Phase 1 test groups and both existing controls ran. These probes assert baseline behavior, not fixes. The separate archived full-suite results and local log locations are in [lifecycle-baseline.md](lifecycle-baseline.md); the archive suites were not rerun for this checkpoint.
- Leave the all-corrections reproduction task open. The [`CompactNow` probe](phase1-probes.md) reaches the generator, not a synchronous server request. Encoding and scheduling are callback-level reproductions; post-append evidence proves the turn committed, not that downstream work is safe to abandon. The lost-acknowledgement control is not crash-recovery evidence.

## Phase 2 operation scope, write policy and legacy adapters (on top of 16f9bfaf1f9e)

Provenance: delegated task `task_a880b570657160b92220308acd88eb0d` wrote this work and then failed on a provider routing error (`temperature is deprecated for this model`) before it recorded evidence. Its plan marks were claims. The parent session read every changed and new file and reran the checks below. Go `go1.26.3 darwin/arm64`, cwd `source/server`, `CERCANO_DISABLE_CREDENTIALS=1`.

Contents:
- `internal/broker/operation_scope.go`: opt-in `OperationScope` per ticket, with registered joins (callback, descendant, accounting, cleanup) and registered write attempts. All state is under the admission leaf lock. No new lock, no callback under the lock.
- `internal/conversation/write_disposition.go`: `WritePolicy` selected at registration decides whether a proven refusal or rollback leaves the write pending or abandoned. Unknown evidence is always uncertain.
- `internal/hostsvc/persistence/legacy_result.go`: adapters that accept only an exact, boundary-matched refusal type as non-entry proof. Wrapped, joined, nil and generic errors give `OutcomeUnknown`.
- No production producer calls the scope or the adapters yet (source search for `OperationScope()`, `RegisterWrite`, `RegisterJoin`, `LegacyWriteResult`, `TaskFinishResult(` outside tests found none). Production behavior is unchanged except the two items below.
- Behavior change for existing callers: `WorkTicket.Complete` now returns `ErrAdmissionStale` for a ticket whose session was already relinquished or replaced (`liveLocked`), in addition to an already-completed ticket.

Parent review findings, both reproduced with a failing test before the fix:
1. A scoped unknown write recorded a history event but did not call the uncertainty observer, so `lifecycle.ticket_uncertainty` would not be logged for converted producers. It also left `FirstFailure` empty. Red: `TestOperationScopeUnknownWriteNotifiesObserver` failed with `observer did not receive the first scoped unknown write`. Fix: `WriteAttempt.Record` delivers the first event to the observer after the lock is released, as `PersistenceFailed` does, and fills `FirstFailure`.
2. `PersistenceFailed` returned `ErrAdmissionStale` on a scoped ticket. Production callers ignore that return value (for example `retained_work.go`), so a legacy failure report on a scoped ticket would be dropped and the scope could complete the ticket. Red: `TestOperationScopeLegacyLatchFailsClosed` failed with `unknown or stale ownership or ticket`. Fix: the legacy report is recorded and `finishLocked` does not complete while it is set. `ResolvePersistence` still refuses a scoped ticket, so this state is a permanent blocker until a producer is converted correctly.

Commands and results:
- `go test -race ./internal/broker -run 'TestOperationScope' -count=50 -timeout=200s`: exit 0. Covers registration versus finalize (join and write), callback completion versus terminal close, a stale handle against a replacement epoch, and bounded diagnostics.
- `go test -race ./internal/broker ./internal/conversation ./internal/hostsvc/persistence -count=1 -timeout=240s`: exit 0.
- `go test ./internal/server ./internal/taskrun ./internal/compactiongen ./internal/recap ./internal/worker -count=1 -timeout=400s`: exit 1. `server`, `taskrun`, `compactiongen` and `recap` passed. `internal/worker` failed in one test, `TestSubscriptionVisionSurvivesWorkerSnapshot` (`subscription_vision_test.go:36`, got model `gpt-6.2-astra`, wanted `gpt-6-astra`). Log: `/tmp/olo-phase2-dependents.log`.
- The same test failed 3 of 3 runs in a `git archive` of committed `16f9bfaf1f9e` that has none of this work, so this work did not introduce it. Its cause was not investigated. `lifecycle-baseline.md` already lists `internal/worker` among the baseline failing packages.
- `go build -o /tmp/olo-phase2-cercano ./cmd/cercano`, `go vet ./internal/broker`, `gofmt -l` on the three packages, `git diff --check`: all clean.

Limits and items carried forward:
- A failed join (for example failed cleanup) blocks its ticket but is not counted as `unresolved` by `Closure.Pending`. Forced relinquish would wait for its timeout instead of refusing at once, unlike the legacy cleanup path. Decide this when cleanup producers are converted (Phase 5) and when close observation reads scope state (Phase 6).
- The race tests start two goroutines from one channel. They exercise both orders over 50 repetitions but do not force each interleaving.
- Full server and CLI suites were not run for this checkpoint. The independent review was outstanding at this checkpoint; see the closure-refusal fixes below.

## Phase 2 review findings — closure refusal

Baseline `edec7b32`, branch `feat/ownership-lifecycle-outcomes`, `go version go1.26.3 darwin/arm64`. The previous failed-join timeout limit above is addressed. `Closure.Status` reads the reserved session under the admission lock. It preserves the old *ticket* count for unknown-persistence refusal, even if several unknown attempts or blocked obligations coexist. Failed joins and proved non-commits that cannot retry behind this fence are counted separately from unknown writes. An in-flight write is neither. No change to retry eligibility, admission, release, recovery classifier or stop authority.

Red regressions were introduced before the fixes. Exact red replay with baseline production files in a temporary Go overlay (no checkout); broker test overlay omitted the later new-API assertions. From `source/server`:

```text
go test -overlay="$d/overlay.json" ./internal/broker ./internal/server -run 'Test(OperationScopeFirstUnresolved|OperationScopeLegacyNonPersistenceReport|ForcedCutoverScopedObligations)$' -count=1 -timeout=120s
--- FAIL: TestOperationScopeFirstUnresolved (0.00s)
    --- FAIL: TestOperationScopeFirstUnresolved/legacy-first (0.00s)
        operation_scope_test.go:325: first unresolved changed: cleanup_failed -> unknown
--- FAIL: TestOperationScopeLegacyNonPersistenceReport (0.00s)
    operation_scope_test.go:339: scope completed with an outstanding obligation
FAIL
FAIL	cercano/source/server/internal/broker	0.758s
--- FAIL: TestForcedCutoverScopedObligations (6.01s)
    --- FAIL: TestForcedCutoverScopedObligations/not-entered (2.00s)
        forced_cutover_test.go:270: expected blocked refusal, got rpc error: code = DeadlineExceeded desc = context deadline exceeded
    --- FAIL: TestForcedCutoverScopedObligations/rolled-back (2.00s)
        forced_cutover_test.go:270: expected blocked refusal, got rpc error: code = DeadlineExceeded desc = context deadline exceeded
    --- FAIL: TestForcedCutoverScopedObligations/cleanup (2.00s)
        forced_cutover_test.go:270: expected blocked refusal, got rpc error: code = DeadlineExceeded desc = context deadline exceeded
FAIL
FAIL	cercano/source/server/internal/server	6.577s
FAIL
```
Exit 1. The reverse diagnostic order and mixed unknown/failed-join ordering already worked. The non-persistence-kind regression simulated an ignored report error before the fix; the final test also requires successful recording.

Final focused runs from `source/server`, exact output (both exit 0):

```text
go test ./internal/broker ./internal/server -run 'Test(OperationScope|ForceSourceRefusalDiagnostics|ForcedCutoverScopedObligations|ForcedCutoverCancelsAdmittedForegroundAndWaitsForWriteback|ForcedPersistenceRefusalClassification|ResumeTerminationOfferAfterSourceRefusal|BoundedPreflightExpirationClassification)' -count=1 -timeout=120s
ok  	cercano/source/server/internal/broker	0.404s
ok  	cercano/source/server/internal/server	4.114s

go test -race ./internal/broker ./internal/server -run 'Test(OperationScope|ForceSourceRefusalDiagnostics|ForcedCutoverScopedObligations|ForcedCutoverCancelsAdmittedForegroundAndWaitsForWriteback|ForcedPersistenceRefusalClassification|ResumeTerminationOfferAfterSourceRefusal|BoundedPreflightExpirationClassification)' -count=1 -timeout=120s
ok  	cercano/source/server/internal/broker	1.482s
ok  	cercano/source/server/internal/server	6.737s
```

Limits: one normal and one race pass of this selection, not full-package or exhaustive scheduling coverage. The cutover test exercises fixture RPC refusal, retained ownership and the old-client fence, not source death; the offer-policy test expects **no offer** for the blocked refusal. No actual stop, live-state exercise, producer conversion, reconciliation, schema or wire amendment. See `producer-inventory.md` for the atomic migration gate. The independent Phase 2 contract and concurrency review is now complete, as recorded in `plan.md`; `3a8c5e69` contains the closure-refusal fixes. This is not verification of any producer conversion.

## Phase 4 — recovered foreground slice

Base: `fd07cb320c62317d7a46cbaccf36d5ada3304a4c`. The inherited foreground changes were tested as an explicit 13-file overlay on an archive of that base, with matching SHA-256 checksums, excluding the in-progress task-storage edits and the dirty plan. Go 1.26.3, darwin/arm64; disposable SQLite, test-owned servers and loopback only. Fresh logs and the overlay manifest: `/tmp/olo-foreground-isolated.8sjWjZ/`. The earlier handoff's lock-contention failure is not reproduced: the recovered clean probes wait for source teardown and synchronize with the lifecycle critical section before resume, not merely ticket sealing. The three failures named in the retained red-review log passed in the fresh selections below. The historical worker snapshot model mismatch was not rerun.

From the isolated `source/server` (all exit 0):

```sh
go test -v -race ./internal/server -run '^(TestForegroundCallbackCloseResume|TestForegroundTerminalDrain|TestPhase1TerminalCloseResume|TestPhase1AssistantPersistence|TestForcedCutoverScopedObligations|TestPreparedForeground(ExecutesAndRetains|StaleNeverExecutes)|TestRealCompletionOrdinaryClose|TestWorkerPersistenceTerminalDrain|TestDevModeSurvivesStoreAndServerRestart)$' -count=3 -timeout=120s
go test -v -race ./internal/broker ./internal/conversation ./internal/hostsvc/persistence -run '^Test(OperationScope|WritePolicyDisposition$|LegacyWriteResult$|RefusedTurnDoesNotHideIndependentOrUnknownFailure$)' -count=3 -timeout=120s
go build -o "$out/cercano" ./cmd/cercano/
```

The foreground probes inject invalid assistant tool-use `json.RawMessage` at the runner/host persistence boundary. They verify the sanitized unsaved error (including with a separate runner error), no stored malformed turn or pending handoff, and ordinary drain/release and reopen with a fresh epoch and stale-writer refusal. Independent unknown writes reported before or after the malformed callback still retain the exact source owner and block reopen; the lost-append-ack control also retains ownership. Neither reporting unsaved output nor inspecting a fixture row reconciles a write.

Remaining gaps: provider collectors can envelope malformed input earlier, so this does not establish provider-to-storage propagation. `RecordTurnContextUsage` still only logs `SaveContextUsage` errors; its obligation policy and a lost-ack test through the actual runner remain open. Other encoding errors and refused downstream scheduling still leave required handoffs pending without a demonstrated settlement path; the controls characterize that inherited behavior, not an approved permanent-block policy. No full suites, other producer conversions, or live operations were part of this checkpoint.

## Phase 7 — resume journal retry and source identity regressions

Tested base: `8125ff9fe859e261c7c7c576f02918fe4c1b3608` on `feat/ownership-lifecycle-outcomes`, with only the `source/server/internal/server/resume_test.go` test diff applied to a disposable `git archive` of that commit. `git apply --check`, `git apply`, and `cmp` against the worktree test file succeeded (patch SHA-256 `da796f3d196f567d2a6ab9076929e067b2f06a32bcd4877a8a6fce7158711675`). Go `go1.26.3 darwin/arm64`.

Exact commands from the archive root, wrapped in the isolation described below:

```sh
/opt/homebrew/bin/go -C source/server test ./internal/server -run '^TestDestinationResume(InterruptedRetries|RejectsSourceAuthAndOwnerRaces)$' -count=3 -timeout=90s -v
/opt/homebrew/bin/go -C source/server test -race ./internal/server -run '^TestDestinationResume(InterruptedRetries|RejectsSourceAuthAndOwnerRaces)$' -count=3 -timeout=90s -v
```

Normal: exit 0 (`1.055s` package time). Race: exit 0 (`3.757s` package time). All subtests passed three times in each mode, with no skips or race reports. An initial shell launcher exited 127 before invoking Go (empty array under Bash nounset). Direct-worktree runs of the same commands then exited 0 (normal, `1.215s`) and 1 (race, compile error `internal/server/phase7_foreground_input_close_test.go:11:2: "time" imported and not used` in an unrelated dirty file). That file was left untouched and excluded from the archive verification. Local runner, sandbox profile and logs: `/private/tmp/resume-verify.K8OihD/`.

The wrapper used `env -i`, `PATH=/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin`, separate disposable HOME/TMPDIR/XDG directories per run, and a disposable GOCACHE with the existing local module cache. Settings: `CERCANO_DISABLE_CREDENTIALS=1`, `GOENV=off`, `GOWORK=off`, `GOTOOLCHAIN=local`, `GOPROXY=off`, `GOSUMDB=off`, `GOVCS=*:off`, `GIT_CONFIG_NOSYSTEM=1`, `GIT_CONFIG_GLOBAL=/dev/null`, `GIT_TERMINAL_PROMPT=0`. The macOS `sandbox-exec` profile denied network except localhost bind/inbound/outbound, denied writes under `/Users`, restricted reads there to the worktree and module cache, and denied the named SecurityServer/securityd/security.agent Mach lookups. The selected fixtures used temporary SQLite state and their own `127.0.0.1:0` gRPC listeners and dial hooks. The sandbox permits loopback in general; test ownership of endpoints comes from the fixture wiring, not from port restrictions in the sandbox.

Both interrupted retries assert one initial observation and none after journal publication, reuse the original operation ID and persisted receipt, and check the handover/receipt on the source request where one occurs. The already-reserved retry does not send a second source request; the response exposes the operation ID, not the receipt. The changed-build case alters only the build on the second resolution and checks identity refusal before either cooperative mutation RPC, with the same owner and epoch retained. Limits: focused fixture coverage only, not a full suite, real process crash, live-state exercise, or exhaustive race proof. No production changes.

## Exact `a0d0ded44e6f` native full run (2026-12-03 UTC)

`revision` records `a0d0ded44e6f60ddffbf264fef79c983b245d0f5` from the linked
`feat/ownership-lifecycle-outcomes` worktree, `full=True`, macOS 26.5.2
(25F84), and Go 1.26.3 darwin/arm64. The committed archive SHA-256 was
`b7983b6433af0563cb616fb2d6daa437535d47442335c53f4a04946b58c4808f`.
Since `c3a215fb`, source changes are test-only fixture changes: the cutover
and close-journey fixtures retry allocation of a listener that would use a
sandbox-denied port. The runner exports the existing deny set to the fixtures
and adds `TestCutoverFixtureListener` to the focused selection. No production,
acceptance-scope, or plan-checkbox changes.

The [native qualification isolation policy](native-qualification.md#isolation-and-limits) was unchanged: the runner used the committed archive and separate
private HOME/XDG/temp trees per step, disabled credentials and credential
service lookup, and kept builds offline and test network access limited to
fixture Unix sockets and permitted loopback. File-content allowlists, write
and signal restrictions, and the accumulated TCP/UDP port deny policy were
not relaxed. The step-specific port sets are snapshots, not a network
namespace. Preflight passed its file, socket, and signal controls against
runner-owned sentinels; no installed host or live provider was exercised.

| Step | Exit / runner result | Evidence |
| --- | --- | --- |
| `preflight`, `server-build`, `cli-build` | 0 / pass each | Controls and both production builds passed |
| `bridge-build`, `bridge-build-race` | 0 / pass each | Matching normal and race server test bridges built |
| `ordinary`, `ordinary-race` | 0 / pass each | `TestOrdinaryCloseJourney`; package 6.071s / 9.115s |
| `pending`, `pending-race` | 0 / pass each | `TestReopenTerminalCloseDeadline` and all five subtests; package 5.591s / 8.363s |
| `server-pending`, `server-pending-race` | 0 / pass each | Nine requested tests (46 test/subtest pass events per mode); package 11.997s / 15.744s |
| `server-full` | 1 / fail | 09:29:10–10:06:29; 16 package and 160 test/subtest failure events; 72 skip events |
| `cli-full` | 1 / fail | 10:06:29–10:06:40; 1 package and 3 test/subtest failure events; 8 skip events |

The run started at 09:25:41 UTC. All six focused invocations had zero JSON
failure or skip events. Each CLI focus ran separately with its matching
bridge; the pending peer scripts the authenticated `PENDING` observation, so
this does not prove end-to-end source generation of that state. The full
suites ran sequentially, server then CLI, each with
`go test -json ./... -count=1 -timeout=10m` (not `-race`). The recorded server
wall time is not a runner watchdog result: `results.tsv` records exit 1 and
`fail`. The runner's aggregate result is nonzero.

**Failure triage.** The server log shows explicit `EPERM` for hard-coded
`/tmp` writes (for example `TestDevelopmentLaunchAuthenticatedConcurrentReuse`),
writes under the read-only archive (`TestCopy_ProducesDistinctSandboxedCopies`),
and fixture dials to ports in that step's deny set (for example
`TestNormalize_Classes/500` on 50251 and
`TestResumeRecoverySupersession/restart-cleanup-failure` on 52555). Other red
results include Git fixture setup and a dyld framework load failure. These
observations do not explain every failure. In particular, the deadline in
`TestPinnedIntermediateFinalStreamOutcome/continuation=false/repairFails=true/Unauthenticated`
(`pinned_session_test.go:439`) and the shutdown wait in
`TestIntentionalShutdownStuckCompaction` (`intentional_quit_compaction_test.go:218`)
remain unexplained, as do the deadlines reported by three
`TestRealCompletionOrdinaryClose` write-failure cases, two
`TestResumeNewDestinationInterruptedTransfer` cases, and
`TestTaskSubscriptionPaginationCursorAndDismissal/deadline-truncation-reproduction`.
Both CLI leaf failures reported `context deadline exceeded`:
`TestCatalogSaveSchedulesFreshDiscovery` (`cloud_catalog_save_test.go:49`) and
`TestFreshCLIRehydratesDevModeFromPersistedConversation/progressive`
(`dev_mode_resume_test.go:89`, also failing its parent). The logs do not
establish whether those deadlines are sandbox effects, flakes, or regressions.

**Skip and artifact limits.** Server skips comprise 57 test/subtest and 15
package events; CLI skips comprise seven test and one package event. The full
CLI suite did not receive `CERCANO_RESUME_PROBE_BINARY`: it skipped the two
explicit journeys and three other bridge-dependent tests. The other two CLI
test skips were terminal tests. Skips are not passes; neither the focused
results nor the full run certify installed-terminal, live-provider,
cross-platform, or crash-recovery behavior. `server-full.worker-base` listed
three leftover paths (`12/w/b636`, `12/w/6730`, `12/w/7a64`); all other
worker-base logs and the signature-based `process.postcheck` were empty.
That postcheck does not prove the absence of detached processes and does not
cancel the recorded path residue.

Raw evidence is local, uncommitted, and temporary at
`/private/tmp/oq.kgoltdd8/logs/`: `revision`, `archive.sha256`, `results.tsv`,
per-step `.command`, `.sb`, port snapshots, and `.exit` files, JSON logs,
fail/skip TSVs, and cleanup diagnostics. The archive and built binaries are
local run artifacts, not release artifacts. Both full-suite gates remain
red. No waiver, landing, or push.
