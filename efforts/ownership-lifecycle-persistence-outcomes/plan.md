# Reliable Close and Resume

Implement the approved spec.md. Success means routine close and reopen without force recovery, not merely fewer error messages. Preserve genuine uncertainty and unfinished authority users. Work in an isolated feature worktree, checkpoint explicit effort files, never push or operate on live hosts/databases without separate authorization. Use disposable stores and test-owned processes. All tasks start pending; source-audit findings are not substitutes for failing probes. Record exact revisions, commands, exit codes, fixture boundaries, and skipped tests in effort verification notes during execution.

### Execution status — 2026-12-04

Phases 1–7 are implemented and verified. Phase 8 gates have been run: independent reviews passed at each checkpoint, the full CLI suite passed (exit 0), and the full server suite passes except the two documented stuck-provider liveness tests ([full-suite VM qualification](full-suite-vm-qualification.md), exact revision `ec2e9b48bc6c`; the branch tip adds verification docs only). Remaining open work: the stuck-provider reopen-before-return limitation (provider isolation, separate effort), reconciliation with current `main`, and local landing with its containment checks.

| Phase | Evidence so far | Still open |
|---|---|---|
| 4–5: producers | All producers converted or conservatively retained per `producer-inventory.md`: foreground, task storage/START, completion wake, route/model, prepared-worker dispatch and ledger, recap, and compaction. Six affected package suites passed with `-race -count=1`; focused close/release/resume regressions passed normally and under race; all Phase 4/5 tests passed in the contained-VM full suite. | Stuck-provider reopen before return (documented limitation; provider isolation is separate work). |
| 6: close observation | `ObserveTerminalClose` implemented and reviewed: bounded cancellation-aware waits, ordinary acquisition after completion, competing-waiter and journal-retry coverage, pending-timeout client advice. All focused tests passed normally and under race. | Nothing substantive; verify again after reconciliation with main. |
| 7: acceptance | Separate diagnostic categories, bounded nonblocking delivery with loss accounting, producer close/reopen matrix, integrated authenticated client close/resume journey, and the [coverage matrix](phase7-coverage-matrix.md) are complete. Installed-terminal journeys (`TestDevHostTerminalPTY`, `TestInstalledProductionColdHost`) passed in the contained guest. | Real-provider and crash-recovery qualification remain out of scope by design. |
| 8: final review and gates | Independent reviews passed at each correction checkpoint. Contained-VM full suites on `ec2e9b48bc6c`: CLI exit 0; server exit 1 with only `TestIntentionalQuitCancelsCompaction(/active-provider)` and `TestIntentionalShutdownStuckCompaction` failing (documented limitation). Production builds passed. Host-side sandbox failures were triaged against baselines; the VM run eliminates those artifacts. | Reconcile with current `main` (5 commits diverged since merge base), rerun gates affected by integration, land locally with containment checks, and publish the final user-visible-behavior report. |

## Phase 1 — Establish the producer and lifecycle baseline

Objective: make the acceptance matrix and actual production wiring executable before changing behavior. Files: internal/broker/admission.go, internal/server/{foreground,retained_work,prepared_worker,prepared_scheduling,task_completion,coexistence,forced_cutover,resume,terminal_lifetime}.go; internal/conversation mutation paths; internal/taskrun/manager.go; internal/{recap,compactiongen}/owned_schedule.go; existing lifecycle/worker tests. Paths are relative to source/server unless specified. Tests: minimal false-blocker reproductions and genuine-uncertainty controls using disposable SQLite, followed by production-wired close/resume fixtures.

- [x] Read repository instructions and execution/verification protocols; create the effort worktree and record starting revision and unrelated status without altering it.
- [x] Refresh the producer inventory against that revision; map each admitted ticket to execution, writes, callbacks, descendants, finalization, and its production constructor.
- [x] Enumerate durable obligations and their existing failure policy, including notification pending/claimed state and task first-terminal-result behavior.
- [x] Record lifecycle transition ownership, lock order, journal publication, exact epoch checks, release commit, OS unlock, cleanup, and response boundaries.
- [x] Reproduce each proposed behavioral correction with the smallest failing probe before production edits; explicitly mark audit hypotheses that do not reproduce.
- [x] Build a reusable real-SQLite close/resume harness with deterministic producer and cleanup barriers; assert durable state, exact epoch, tickets, and stale-writer refusal.
- [x] Inventory the existing wire contract for observing an already-started close. Prove whether it can distinguish pending clean drain, failed obligations, complete teardown, and legacy absence without mutating launch state.
  - [x] If this cannot be represented safely with existing capabilities, stop and present the required protocol design amendment; do not guess from generic busy strings or silently add an incompatible protocol/schema change.
- [x] Capture baseline full-suite failures separately from reproductions; retain logs without attributing failures to load or the feature without evidence.

## Phase 2 — Define storage evidence and shared operation accounting

Objective: establish one completion contract without creating another ownership authority. Files: internal/broker admission/outcome code, internal/hostsvc/persistence/outcome.go and adapters, internal/conversation outcome types and ownership_fence.go; focused new contract tests beside those packages. Tests: multiple obligations, concurrent registration/finalization, stale epochs, independently uncertain writes, rollback/commit evidence, and legacy adapters.

- [x] Define typed storage evidence for non-entry, acknowledged commit, authoritative no-op, proven rollback, and unknown outcome; preserve ordinary error identity separately.
- [x] Define which required obligations may be safely abandoned versus remain pending after a known rollback or refusal; preserve existing business semantics.
- [x] Implement the shared operation scope with immutable admitted identity, registered work/descendants, persistence obligations, lifetime state, and once-only finalization integrated with broker tickets.
- [x] Enforce monotonic uncertainty and preserve multiple independent unresolved obligations; a later success or cancellation must not clear an earlier unknown write.
- [x] Close registration atomically with finalization; prevent late callbacks, duplicate completion, or replacement epochs from resurrecting or completing the wrong work.
- [x] Provide conservative adapters for unconverted producers and legacy stores. Keep existing proven-refusal behavior until equivalent evidence is established.
- [x] Bound diagnostic snapshots and reclaim settled bookkeeping without truncating authoritative unresolved accounting.
- [x] Test contention and lock ordering under race detection, including registration versus finalize and callback completion versus terminal close.
- [x] Independently review the contract and concurrency invariants before converting all producers; resolve findings within the approved design.

## Phase 3 — Establish evidence at the actual storage boundaries

Objective: stop deriving write outcomes from generic errors. Files: internal/conversation/{store,tasks,ownership_fence,dispatch_event,chat_route,dead_owner}.go and actual corresponding files discovered in Phase 1; internal/hostsvc/persistence mutation adapters. Tests: real SQLite statement/transaction paths, exact refusal/no-op proofs, rollback, commit, and lost acknowledgement.

- [x] Instrument transaction and mutation entry, statement execution, rollback, and commit at authoritative boundaries for every in-scope mutation.
- [x] Distinguish validation, initial reads, encoding, ownership refusal, and pre-entry cancellation from entered mutations; never broaden a safe proof by searching arbitrary joined errors.
- [x] Preserve owner/store/epoch checks and task first-terminal-result semantics when establishing authoritative no-op evidence.
- [x] Account for multiple writes and committed partial progress within one operation; keep required downstream obligations explicit.
- [x] Preserve conservative handling when rollback or commit cannot be proven; successful test inspection of durable data must not act as production reconciliation.
- [x] Add statement-abort, actual committed-save/lost-acknowledgement, independent write failure, wrapped/joined refusal, and unknown-adapter controls.
- [x] Exercise cancellation during storage where a deterministic driver seam exists; document unsupported fault-injection boundaries rather than claiming full timing coverage.
- [x] Run repeated storage/outcome race tests and verify no schema migration or live database access was introduced.

## Phase 4 — Convert foreground and task completion producers

Objective: use the shared scope for foreground work, task launch/termination, and completion notifications without changing retry or acknowledgement policy. Files: internal/server/{foreground,retained_work,task_completion,session_model}.go; internal/taskrun/manager.go; internal/hostsvc/persistence/persistence.go and tool/task adapters; real_completion_close_test.go and worker_persistence_drain_test.go. Tests: real mutation and completion paths through terminal release and fresh-owner resume.

- [x] Convert foreground input/output persistence, separating read/encoding failures and post-write scheduling failures from storage uncertainty. *(Verified: malformed tool input, lost input/output acknowledgement, context-usage scoped registration, and refused recap scheduling each distinguish proven non-entry, committed, and unknown outcomes through close/resume.)*
- [x] Convert task insertion and terminal persistence; duplicate terminal handling preserves the existing result and wake claim with authoritative evidence. *(Verified: `phase4_task_storage_test.go`, `phase4_task_claim_commit_test.go`, typed START registration incl. storage-panic accounting, and scoped budget-pause storage.)*
- [x] Convert completion wake setup, follow-up execution, notification acknowledgement, and callback completion into distinct obligations. *(Verified: `phase4_completion_wake_test.go`, `real_completion_close_test.go`, `owned_completion_test.go`.)*
- [x] Preserve interrupted notification handling as pending/claimed for later human handling; do not reset claims, acknowledge prematurely, or automatically replay follow-ups.
- [x] Convert route/model mutations and other production callbacks identified by the producer inventory; record failures before response delivery can be lost. *(Verified: route SET/CLEAR incl. authoritative absent-clear no-op, direct-SessionModel compatibility, dispatch-event `OutcomeNotEntered`, prepared-worker ledger read/update classification.)*
- [x] Test each producer's success, ordinary execution failure, safe cancellation, known no-op, and uncertain-write path through actual close/release/resume.
- [x] Verify a response-delivery error alone does not imply uncertain persistence, while mutation evidence survives EOF or canceled transport.
- [x] Check production constructor wiring, run affected package/interface race tests, and checkpoint the converted producer group.
  **Verification checkpoint — 2026-12-01 (implementation worktree):** `TestPhase4TaskStorageSQLite` passed all four cases (insert lost acknowledgement, insert rollback, finish rollback, duplicate stop callback). `TestPhase4CompletionWakeSQLite` passed all three cases (committed, pre-canceled, commit failed). Both groups passed once normally and three times under `-race`; `go test -race ./internal/taskrun -count=1 -timeout=120s` also passed.
  **Status — 2026-12-04:** Phase 4 complete. All Phase 4 tests passed in the contained-VM full suite at `ec2e9b48bc6c`; affected package race suites passed on `e0ef4b3cfb1a` and later candidates; every producer correction was independently reviewed.

## Phase 5 — Convert workers, descendants, recap, and compaction

**Quit/compaction checkpoint — 2026-12-01:** Correction `44b2fe84ac6b` passes `TestIntentionalQuitCancelsCompaction` (both cases), verified with a focused race run. The active-provider case allows the old provider to return **before** reopen.

**Status — 2026-12-04:** All conversion items below are complete and verified; the open item is only the stuck-provider reopen-before-return limitation. A summary provider that ignores cancellation retains authority until the call returns; `TestIntentionalQuitCancelsCompaction/active-provider` and `TestIntentionalShutdownStuckCompaction` fail by design in the contained-VM full suite (`full-suite-vm-qualification.md`), and the documented exception in `phase5-compaction.md` covers exactly these two tests. Releasing on timeout alone would be unsafe; provider isolation is separate work. Do not count that case as a passing reopen.

Objective: make all remaining producer lifetimes and durable obligations follow the same completion rules. Files: internal/server/{prepared_worker,prepared_scheduling,prepared_reload}.go; internal/worker/{host,retirement,accounting_connections,spawn}.go as needed; internal/{recap,compactiongen} implementations; internal/hostsvc/persistence owned adapters. Tests: prepared auxiliary joins, compaction terminal resume, real worker transport, callback barriers, accounting drain, and owned-process Wait.

- [x] Convert prepared authority and descendant completion; preserve execution diagnostics without allowing ordinary auxiliary errors to masquerade as failed joins. *(Scoped admission replaced the retained-write latch; descendant completion joins bottom-up; safe auxiliary completion no longer creates false join blockers.)*
- [x] Track callback joining, accounting retirement, process containment, and cleanup separately; keep authority retained until its users actually finish. *(Callback joining precedes authority close; bounded retirement dispositions with sticky unsafe escalation; owner-pipe host-death exit; owned-process reaping observable.)*
- [x] Preserve bounded worker containment independent of a noncooperative callback and observable owned-process reaping; kill requests do not prove exit.
- [x] Convert recap and compaction registration, initial reads, inference, partial progress, writeback, and finalization to explicit obligations. *(Recap: scoped title/callback writes with independent unknowns; compaction: scoped checkpoint/usage/callback obligations with nonce-bound lost-acknowledgement verification.)*
- [x] Reproduce and correct remaining pre-write false-blocker paths using source evidence plus actual data; do not suppress generic cancellation or unknown errors. *(Recap/compaction initial reads, dispatch `OutcomeNotEntered`, ledger read/update pre-entry refusals each reproduced red and fixed green with independent-uncertainty controls.)*
- [x] Test provider failure, queued cancellation, inference cancellation, pre-mutation cancellation after partial candidate progress, real partial commit/lost acknowledgement, and independent write failure.
- [x] Exercise real transport and production-installed callbacks plus terminal close and replacement resume; include blocked callbacks and failed descendant cleanup as negative controls. *(`process_close_probe_test.go` incl. descendant-cleanup-failure case; installed ledger/dispatch corrections verified through real worker transport.)*
- [x] Verify every producer in the inventory is converted or explicitly conservative with a documented compatibility reason; remove duplicate latches/classification only when their replacement is tested.
- [x] Run affected package race suites and independently review lifetime, authority, and persistence boundaries. *(Six affected package suites passed `-race -count=1`; recap, compaction, dispatch, ledger, and START corrections each passed independent review.)*

## Phase 6 — Coordinate an existing close with ordinary resume

Objective: finish the existing close, then acquire, without rewriting its completion callback or claiming ownership early. Files: internal/server/{coexistence,lifecycle_controls,forced_cutover,resume,resume_gate,terminal_lifetime,launch_receipt,live_recovery}.go and broker closure code; pkg/agentclient lifecycle/session handling; source/clients/cli/internal/ui/{dev_host_reopen,dev_host,contained_recovery}.go where required. Tests: authenticated close/resume overlap, canceled waits, two destinations, journal retry, and genuine blocked drain.

- [x] Implement one exact-owner close completion result covering durable release and required unlock/cleanup; separately represent post-commit cleanup failure. *(`terminal_close_observation.go`: authenticated, read-only, exact source/owner tuple; `PENDING` through cleanup, `BLOCKED` on cleanup failure, `COMPLETE` after required unlock/cleanup.)*
- [x] Observe the already-started close through the verified contract from Phase 1; never use mutating LifecycleList as a harmless status probe. *(Ordinary resume preflight uses `ObserveTerminalClose`, not `LifecycleList`.)*
- [x] Add bounded cancellation-aware waits without lifecycle-wide locks across wait or peer I/O; canceled waiters must not cancel the close or mutate journals. *(Per-conversation resume gates, bounded observation polling; cancellation isolation verified in `resume_terminal_close_test.go`.)*
- [x] On completed close, attempt normal destination acquisition, initialization, and current/admissible readiness validation. *(Readiness rechecks durable ownership, usable capability, and open admission; `Ready`/`CurrentOwner` correctly reported on saved-handover retry.)*
- [x] Handle another valid acquirer winning the released interval through existing conflict policy; do not promise the selected destination will win.
- [x] Keep normal destination-specific transfer unchanged when no terminal close is underway; do not add transfer metadata to a captured release callback.
- [x] Prevent a clean pending close or its wait timeout alone from creating termination consent; preserve existing explicit recovery eligibility for genuinely blocked or uncertain outcomes. *(Authenticated `PENDING` followed by evidence loss, `Unimplemented`, or `BLOCKED` refuses publication, force, and recovery; timeout yields the typed `TERMINAL_CLOSE_PENDING` advice only.)*
- [x] Preserve incoming acceptance and receipt cleanup on the release-then-acquire path, including retries and source disappearance; no bulk clearing of unrelated participation. *(Retry reuses the saved handover/receipt; changed source build refused before cooperative mutation.)*
- [x] Test repeated requests, concurrent completion, same-conversation serialization, unrelated conversation progress, old peers, stale epochs, closed admission, cleanup/unlock failures, and journal publication uncertainty. *(`TestResumeCompetingTerminalCloseWaiters`, `TestDestinationResumeInterruptedRetries`, competing-destination, and stale-epoch coverage passed normally and under race.)*
- [x] Test the client reports waiting, conflict, blocked, or ready accurately and does not replay Chat or silently change destination/consent identity. *(`TestReopenTerminalCloseDeadline` and `pending_close_reopen_test.go`: wait-and-retry advice after repeated authenticated `PENDING`; no stop prompt, replay, or follow-on command.)*

## Phase 7 — Diagnostics and full user-journey acceptance

Objective: make every retained blocker explainable and prove ordinary close/reopen without force recovery in the production wiring. Files: broker diagnostic snapshots, internal/server lifecycle diagnostics, internal/failurelog, production constructor tests, process-close probes, agentclient/CLI model integration tests, and effort verification documentation. Tests: privacy, stalled sink/overflow, producer matrix, and integrated authenticated client/server/process journeys.

- [x] Emit separate categories for unfinished execution, joins/cleanup, required persistence pending, and uncertain persistence, with immutable owner/epoch and real task/operation attribution. *(Scoped write/join/fenced-required categories in `Closure.Status`; safe causal categories with first-cause stability.)*
- [x] Preserve first uncertainty and independent obligations; unknown attribution remains explicit, never inferred from neighboring logs or current ownership.
- [x] Verify bounded nonblocking diagnostic delivery and loss accounting; overflow, unavailable sinks, and history eviction must not affect completion or readiness. *(Queued `LogDiagnostic` with loss counting; observer delivery after lock release; live closes remain recognizable despite bounded history.)*
- [x] Run the close/reopen matrix for all converted producers and assert no force offer or stop call on every safe-completion case. *(See `phase7-coverage-matrix.md` and per-producer Phase 4/5 regressions.)*
- [x] Run uncertainty and lifetime negative controls through the same production paths; assert original ownership remains protected and destination cannot report ready.
- [x] Exercise an integrated client close/resume journey with authenticated transport, production host construction, relevant real worker processes, restored history, usable fresh binding, and stale-binding refusal.
- [x] Release and join all test-owned barriers, goroutines, processes, and diagnostic writers; do not equate pending counters or kill signals with completed teardown. *(Foreground-input fixture teardown race found and fixed: cleanup joins the drain callback lifecycle section before disposing resources.)*
- [x] Publish a coverage matrix separating SQLite/transport/process/client-model acceptance from installed-terminal, real-provider, platform, and actual crash-recovery qualification. *(`phase7-coverage-matrix.md`; installed-terminal journeys `TestDevHostTerminalPTY` and `TestInstalledProductionColdHost` subsequently passed in the contained guest — see `guest-installed-verification.md`.)*
- [x] Document old-host limits and why already-retained legacy tickets may still require explicit recovery after deploying the fix.

Ordinary-close bridge sandbox follow-up: [bind reproduction and isolated normal/race verification](ordinary-close-bridge-isolation.md).

## Phase 8 — Independent review, exact-revision gates, and local landing

Objective: deliver reviewed, verified systemic behavior without masking baseline failures or modifying live state. Files: final affected production/test files and effort verification notes. Tests: exact-revision full server and CLI suites, focused repeated race tests, affected package/integration race suites, production builds, and whitespace checks.

[Native macOS runner and local evidence](native-qualification.md) (no VM or live-host qualification).

- [x] Obtain independent review of storage evidence, scope completion races, all producer migrations, actual production wiring, close/resume journal handling, legacy compatibility, and privacy. *(Independent reviews passed at each correction checkpoint: Phase 2 contract (`3a8c5e695db2`), dispatch/ledger, recap (`d90d96351903`), compaction (`898698631c9f`), task START (`70fcc0f1c`), budget pause (`df24da345324`), readiness/current-owner, resume journal, and close-observation reviews.)*
- [x] Resolve findings and rerun their failing probes before broader gates; record changes against the approved specification.
- [x] Run focused repeated race tests for operation registration/finalization and the complete safe/uncertain close-resume matrix. *(Focused race gates passed at each candidate; explicit ordinary-close and pending-close journeys passed normally and under race without skips.)*
- [x] Run affected package and interface integration race suites, full server and CLI normal suites, and production server/CLI builds sequentially on the final revision; retain commands, exits, and full logs. *(Contained-VM full suites at `ec2e9b48bc6c` — CLI exit 0; server exit 1 with only the two documented stuck-provider tests failing. Production builds passed. Logs: `/tmp/FullSuiteVMQual-ec2e9b48bc6c.TgGJ7H/`. The branch tip above `ec2e9b48bc6c` adds verification docs only, so these results apply to the current revision.)*
- [x] Investigate failed gates with bounded baseline comparisons; do not call a failing suite green or weaken assertions/timeouts to land. Escalate any unresolved landing exception for explicit approval. *(Host-side sandbox failures triaged against exact baselines: port-denylist collisions, `/tmp` fixture paths, Xcode framework reads, PTY allocation; the contained-VM run eliminates those artifacts. The two remaining failures are the documented stuck-provider limitation — an accepted exception recorded in `phase5-compaction.md`, not an unresolved regression.)*
- [ ] Reconcile with current main through delegated Git workflow; verify preserved patches and rerun gates affected by integration on the exact landing candidate. *(Open: effort branch is 107 commits ahead of merge base; `main` has advanced 5 commits since.)*
- [ ] Checkpoint and land locally only after required gates and review; never push without explicit instruction.
- [ ] Verify branch/SHA containment and safely remove the landed worktree when clean; otherwise report its exact path and retained artifacts without force deletion.
- [ ] Report achieved user-visible behavior, verification limits, remaining old-host recovery requirements, and deployment status. No live-host repair, restart, or historical causal claim is implied by landing.
  ### Phase 4 foreground handoff — partial tree on `fd07cb320c62317d7a46cbaccf36d5ada3304a4c`
                      
                      - No checkpoint. Reviewed the inherited diff and both new files; no implementation edits. Disposable fixture SQLite, test servers/loopback only. From the worktree root:
                        - `go -C source/server test -race ./internal/server -run '^(TestForegroundCallbackCloseResume|TestPhase1AssistantPersistence)$' -count=1 -timeout=45s` — exit 1. Only `committed` failed: fresh resume hit `conversation "chat" lock contention: resource temporarily unavailable`. The test calls resume immediately after `w.finish()`; sealing a ticket is not proof of release/unlock. For the Phase 4 clean case, synchronize with actual source teardown as in `TestPhase1TerminalCloseResume/clean`, then assert fresh epoch and stale-writer refusal; do not mask overlap with sleeps or force recovery.
                        - `go -C source/server test -race ./internal/server -run '^TestPreparedForeground(ExecutesAndRetains|StaleNeverExecutes)$' -count=1 -timeout=45s` — exit 0. Full suites not run.
                      - No unsafe release observed in the lost-append-response or independent legacy-error controls: both retained the exact source epoch. This does not cover every foreground write: `RecordTurnContextUsage` still only logs `SaveContextUsage` errors. Establish its obligation policy and test lost acknowledgement through the actual runner before claiming foreground safety.
                      - Encoding failure (no append) and refused scheduling (assistant append committed) both leave `JoinRequiredHandoff` open with no retained completion handle. The tests assert indefinite blocking, not that policy requires it. Decide separately whether the undelivered output and the refused downstream schedule must survive this turn; if required, identify the settlement path, otherwise test safe release without clearing independent uncertainty. Phase 4 remains partial.
