# Phase 7 diagnostic verification

**Result: focused diagnostic coverage passed in normal and race modes; Phase 7 acceptance remains open.** The authenticated CLI close/reopen journey failed before close in both modes. The production-wiring passes are useful fixture evidence, not credential-disabled journey passes.

## Checkpoint and isolation

Tested `12f11e6a55c1b4a634f8ea98fafdd0cce073adb4` (`Verify ordinary client close and destination reopen across a worker subprocess`), not workspace HEAD or the dirty checkout. `git archive --format=tar 12f11e6a55c1b4a634f8ea98fafdd0cce073adb4 | cmp - "$R/checkpoint.tar"` matched; tar SHA-256 `609427ca04d837815f8338787c204df343a3ebc1a49c39d948e6c306be2beaee`. Extraction was checked against the tar (4,413 entries, including file bytes and symlink targets; no extras). `R=/private/tmp/cercano-p7.Tetbe2`; source root was `$R/archive`. Go: `go1.26.3 darwin/arm64`.

The runner used `sandbox-exec -f "$R/isolation.sb" /usr/bin/env -i`, `PATH=/opt/homebrew/bin:/usr/bin:/bin`, `CERCANO_DISABLE_CREDENTIALS=1`, `GOENV=off GOWORK=off GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOVCS='*:off'`, `GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0`. `HOME`, `TMPDIR`, and `XDG_{CONFIG,DATA,CACHE,STATE}_HOME` were `home,tmp,config,data,cache,state` under per-mode fixture roots (`$R/<mode>-core`, `-extra-broker`, `-extra-lifecycle`, or `-journey`). `GOCACHE=$R/gocache`; prepopulated `GOMODCACHE=/Users/bryancostanich/go/pkg/mod` was allowed read access only. The sandbox denied home-tree reads/writes except that cache read, security-service lookups, and non-loopback IP networking. Loopback was for fixture transport, not permission to use a running local application. The production logs' Ollama `offline` warning comes from an injected probe returning `offline`, not evidence of contacting a local provider. No live application state was used. The fixture's internal credential override is described below; the command environment alone does not prove that the flag stayed set inside a test.

## Commands and results

The following are test argv after the isolation prefix above. Run each once as written and once with `-race` immediately after `test`. `S=$R/archive/source/server`, `C=$R/archive/source/clients/cli`, `D=$R/<mode>-journey`. The CLI command sets `CERCANO_RESUME_PROBE_BINARY=$D/host` inside the clean environment. The actual argv, output and exit code for each run were recorded as `$R/logs/<mode>-<selection>.{command,log,exit}`.

```sh
go -C "$S" test -v ./internal/broker -run '^(TestOperationScope.*|TestTerminalDrain.*|TestTicketDiagnosticAttributionAndFences|TestDiagnosticInventoryBoundedAndCopies|TestClosureDiagnosticLifecycle|TestSafeFirstCause|TestFirstFailureSurvivesDiagnosticLoss|TestFailureDiagnosticSafeAndImmutable)$' -count=1 -timeout=90s
go -C "$S" test -v ./internal/failurelog -run '^(TestDiagnostic.*|TestLossObservableNonrecursiveAndPrivate|TestSynchronousSinkHoldsProducerLock|TestPrivateWriterRequiresPreparedDestination|TestDefaultPath|TestLog.*|TestNilWriterNoops)$' -count=1 -timeout=90s
go -C "$S" test -v ./internal/server -run '^(TestGenerationDiagnostic.*|TestResumeFailedReloadReproduction|TestLifecycleSnapshotControlWorkAttachmentsAndMismatch|TestLifecycleResumeDeniedLoggingPrivacy|TestForceSourceRefusalDiagnostics|TestRelinquishSourceAttachmentDiagnostics|TestClosureConflictClassification|TestCompletionDirectFailureDiagnostic|TestSharedCompletionReporterPreservesSafeCauses|TestRetainedWriteReporterPreservesSafeCauses|TestStalledDiagnosticSinkLeavesLifecycleAvailable|TestPersistenceDiagnosticOriginalAdmission|TestAccountingConfigurationDiagnosticPrivacy|TestObserveTerminalClose.*|TestResumeTerminalCloseOverlap|TestResumeCloseObservationPolicy|TestLogResumeRPCFailureRecordsDBDiagnostics|TestPhase4ForegroundInputAppendAcknowledgement)$' -count=1 -timeout=120s
go -C "$S" test -v ./cmd/cercano -run '^TestProductionResume(DuringTerminalDrain|OwnershipAfterClose)$' -count=1 -timeout=120s
go -C "$S" test -v ./internal/broker -run '^TestScopedInputAppendFirstReporter$' -count=1 -timeout=120s
go -C "$S" test -v ./internal/server -run '^(TestForcedCutoverScopedObligations|TestForcedCutoverCancelsScopedDispatchAndReleasesChild|TestForegroundCallbackCloseResume|TestPreparedSchedulingFinalCallbackShutdownJoin|TestPreparedSchedulingScopedPersistenceFailure|TestPreparedWorkerCloseWaitsForHostCallbacks|TestPreparedScopedDispatch|TestPreparedDispatchFailureRetainsScope)$' -count=1 -timeout=120s
go -C "$S" test -c -o "$D/host" ./cmd/cercano
go -C "$C" test -v ./internal/ui -run '^(TestOrdinaryCloseJourney|TestCloseSessionFinalClientDetachedAndFailure)$' -count=1 -timeout=120s
```

| Selection | Normal | Race |
| --- | --- | --- |
| broker | 0, 20 top-level passes | 0, 20 passes |
| failurelog | 0, 11 passes | 0, 11 passes |
| lifecycle | 0, 26 passes | 0, 26 passes |
| production | 0, 2 passes (synthetic dependencies; see credential caveat) | 0, 2 passes (same caveat) |
| extra-broker | 0, 1 pass | 0, 1 pass |
| extra-lifecycle | 0, 8 passes | 0, 8 passes |
| bridge | 0, binary compiled | 0, race binary compiled |
| cli | 1, journey failed; detached/failure control passed | 1, same |

## Blocker reporting at the checkpoint

- **Unknown writes and first cause.** `internal/broker/ticket_diagnostics.go` separates unreported/in-flight writes, required writes pending, and outcome-unknown writes. `operation_scope.go` retains independent attempts and joins when execution returns; first failure is evidence, not settlement. `forced_cutover.go` keeps legacy uncertain-ticket counts distinct from scoped unknown attempts and from failed joins and fenced required retries. Counts can overlap; do not sum them as independent tickets. `TestOperationScopeIndependentUnknowns`, `TestOperationScopeClosureStatus`, `TestScopedInputAppendFirstReporter`, and `TestFirstFailureSurvivesDiagnosticLoss` exercise these distinctions. The mixed forced-cutover case preserves source fencing and gives unknown persistence refusal precedence; this does not erase the other obligations.
- **Unmet handoffs and joins.** The ticket inventory reports execution state, `PendingHandoffs`, `OutstandingJoins` and `JoinFailures` (failed joins are a subset). The foreground and completion paths register required handoff joins; prepared worker cleanup reports its result to the scoped cleanup join. Selected scope, forced-cutover, callback close/resume, prepared-dispatch and shutdown-join tests exercise retained obligations. `Closure.Status` is a narrower view: it exposes failed joins and fenced retries, not a detailed inventory of every pending handoff. Terminal observation returning pending is not proof that execution is the only work left.
- **Exact epoch.** `admission_diagnostics.go` copies local accounting for the exact owner; owner mismatch does not expose another epoch's session snapshot. Host-wide counts are separate. Tickets retain original owner and the first known operation ID; persistence reporting takes admitted metadata, not the current owner. `TestTicketDiagnosticAttributionAndFences`, `TestLifecycleSnapshotControlWorkAttachmentsAndMismatch`, `TestPersistenceDiagnosticOriginalAdmission`, and `TestObserveTerminalClose` cover these boundaries. Terminal observation requires the exact source owner and reports no evidence on wrong identity, stale/unavailable status, or absent history. Its completed state permits only normal acquisition, not an ownership claim. The production loopback fixture tests preserve the original owner during uncertain drain, check a fresh epoch on safe resume, and refuse a stale binding.
- **Loss and stall.** `internal/failurelog/diagnostic.go` uses a nonblocking async path (32 queued entries, 64 KiB/event); oversize, unavailable/closed sink, overflow and failed/short writes count as loss. Pending includes in-flight delivery, not durability; a blocked writer need not exit until its sink unblocks. `TestDiagnosticStalledSinkBoundedDeliveryAndClose`, `TestDiagnosticShortWriteAndOversizeLoss`, `TestDiagnosticConcurrentCaptureClose`, and `TestStalledDiagnosticSinkLeavesLifecycleAvailable` cover bounded capture and lifecycle progress. `TestDiagnosticInventoryBoundedAndCopies` covers finite broker inventory; broker transition eviction is a host-ring count and writer losses are host-wide (including non-diagnostic loss), not per-owner delivery acknowledgments. Terminal-close history is separately bounded (64 close acceptances).
- **Privacy and attribution.** `internal/server/lifecycle_diagnostics.go` emits narrow fields and withholds caller identifiers and blocker details before target selection/authentication; authenticated refusal can include exact-scope identity and a local snapshot, not raw errors, bodies, endpoints, paths or receipts. `TestLifecycleResumeDeniedLoggingPrivacy`, `TestForceSourceRefusalDiagnostics`, `TestAccountingConfigurationDiagnosticPrivacy`, `TestFailureDiagnosticSafeAndImmutable`, and `TestLossObservableNonrecursiveAndPrivate` exercise selected boundaries. Unknown phase or mutation outcome has an explicit `unknown` value; unavailable operation metadata can be absent. These tests do not prove that every producer supplies real task and operation IDs or renders missing attribution explicitly. Do not infer identity from adjacent logs.

## Actual finding and missing acceptance

**Reproduced fixture defect:** `TestOrdinaryCloseJourney` fails at `source/clients/cli/internal/ui/ordinary_close_journey_test.go:67`: `agent credential isolation required: agent did not attest disabled credentials`. The bridge is launched with `CERCANO_DISABLE_CREDENTIALS=1`, but calls `startOrdinaryGenerationFixture`, which sets it to `0` (`source/server/cmd/cercano/ordinary_generation_test.go:61`). The agent policy reports `secrets.CheckAllowed() != nil` and the isolated client correctly refuses the resulting attestation. The fixture uses a memory store and a native-credential trap; that is not equivalent to policy-disabled credentials. The same fixture is used by production drain tests, so their green output is behavioral evidence only. A successful bridge build or child `PASS` does not make the CLI test pass. Isolation was not relaxed to get a green result. No production blocker-reporting defect was reproduced by the selected tests.

- No successful integrated authenticated CLI/worker journey with credentials disabled. Restored history, usable fresh binding, stale-binding refusal and joined end-to-end teardown were not verified together in that run. The same-process production fixtures and their admitted-write injection are narrower evidence.
- No exhaustive close/reopen and uncertainty/lifetime matrix for all converted producers, including an assertion of no force offer or stop call for every safe case. Per-producer attribution and privacy across the full matrix, cancellation-ignoring providers, and end-to-end progress through diagnostic eviction or sink failure remain unqualified. Selected barrier and process cleanup checks do not certify every test-owned resource has joined in the missing journey.
- Historical matrix and ordinary-close notes are interim evidence, not a substitute for a green exact-checkpoint run under these constraints. No full normal/race/build gates, installed-terminal or real-provider qualification, other platforms, or actual commit/unlock crash recovery were attempted. An old host without exact-epoch observation, a timeout, or a missing process supplies no release evidence; existing journals still need exact receipt reconciliation and already-retained legacy tickets may require explicit recovery.

The original diagnostic checkpoint contained only this note; it did not change implementation or plans.

## Ordinary close journey fixture follow-up

Ran from the execution workspace based on `8c4d97a2d7cea3e3f9641fd6171a8bf0797d0408` (Go `go1.26.3 darwin/arm64`), not from the archived checkpoint above. With the unchanged bridge compiled and passed explicitly to the CLI, `TestOrdinaryCloseJourney` reproduced `agent credential isolation required: agent did not attest disabled credentials` at line 67 (CLI exit 1; bridge build exit 0).

The native recovery destination constructs its prepared graph with fake memory credentials and restores the disabled policy before registering/serving RPCs. The ordinary graph does not require a credential store at construction, so this journey now preserves the harness's disabled policy throughout construction and serving. Its injected credential opener traps any call, and the existing before-serve wiring hook checks the real `GetCredentialPolicy` on both graphs. The CLI still checks attestation across the authenticated transport. Other users of the shared test helper keep the previous memory-store behavior.

Commands from the repository root (`R=/private/tmp/cj7.vu4KDf`; `G=/opt/homebrew/bin/go`). `"$R/run"` applied `sandbox-exec` and `env -i`, private `HOME`, `TMPDIR`, XDG directories and `GOCACHE` under `$R`, `CERCANO_DISABLE_CREDENTIALS=1`, `GOENV=off GOWORK=off GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOVCS='*:off'`, and disabled global/system Git config and prompts. The sandbox restricted real-home tree access to workspace and module-cache reads, denied security-service lookups, and restricted IP transport to loopback. Only test-owned listeners and synthetic dependencies were used. Logs are under `$R/logs`.

```sh
# Before the fixture edit:
"$R/run" "$G" -C source/server test -c -o "$R/host-before" ./cmd/cercano
"$R/run" /usr/bin/env CERCANO_RESUME_PROBE_BINARY="$R/host-before" "$G" -C source/clients/cli test -v ./internal/ui -run '^TestOrdinaryCloseJourney$' -count=1 -timeout=120s

# After the fixture edit (Bash):
for mode in normal race; do
  flags=(); if [[ "$mode" == race ]]; then flags=(-race); fi
  "$R/run" "$G" -C source/server test "${flags[@]}" -c -o "$R/host-$mode" ./cmd/cercano
  "$R/run" /usr/bin/env CERCANO_RESUME_PROBE_BINARY="$R/host-$mode" "$G" -C source/clients/cli test "${flags[@]}" -v ./internal/ui -run '^TestOrdinaryCloseJourney$' -count=1 -timeout=120s
done
```

Both post-fix bridge builds exited 0. The CLI journey ran without skipping and passed normally (`6.281s` package time) and with race instrumentation on the CLI, bridge, and copied worker executable (`9.383s`). This closes the focused credential-disabled journey gap above: safe close, fresh destination binding, stale-binding refusal, history restoration, and worker exit after bridge teardown. It does not qualify launcher/PTY operation, separate host processes (both host graphs are in the bridge), real providers, mid-write or crash recovery, full suites, or Phase 7 acceptance as a whole. The historical diagnostic results above were not rerun.
