# Reliable Close and Resume

Implement the approved spec.md. Success means routine close and reopen without force recovery, not merely fewer error messages. Preserve genuine uncertainty and unfinished authority users. Work in an isolated feature worktree, checkpoint explicit effort files, never push or operate on live hosts/databases without separate authorization. Use disposable stores and test-owned processes. All tasks start pending; source-audit findings are not substitutes for failing probes. Record exact revisions, commands, exit codes, fixture boundaries, and skipped tests in effort verification notes during execution.

### Execution status — 2026-12-02

Phases 1–3 are complete. Phases 4–5 are the next implementation checkpoint: review the remaining producers against `producer-inventory.md`, reproduce any newly identified false blocker, and pair its correction with an independent uncertain-write control. Quit requests cancellation, but a summary provider that ignores cancellation can still hold authority until it returns. Do not count that case as a passing reopen.

| Phase | Evidence so far | Still open |
|---|---|---|
| 4–5: producers | Six full package suites passed with `-race -count=1` on archived `e0ef4b3cfb1a`: broker, conversation, taskrun, hostsvc/persistence, recap, compactiongen. Individual exits: `/tmp/cercano-interim.SkpKKPg5/exits.tsv`. | Finish producer review and verify the combined changes. This run did not cover the full server or worker suite. |
| 6: close observation | Focused tests cover waiting for an exact source epoch to close, refusing uncertain writes, and ordinary acquisition after completion. | Verify on the final candidate. Completion is permission to attempt acquisition, not a guarantee that this destination wins. |
| 7: acceptance | Selected diagnostics passed normally and under race detection on `12f11e6a55c1`. The ordinary journey failed before close on credential attestation; fixture correction `f945179fa037` kept credentials disabled and preserved the client check. The explicit-bridge `/quit` and reopen test then passed without skips, normally and with client, bridge, and worker race-instrumented. See [verification and commands](phase7-diagnostic-verification.md). | Cross-check the remaining [coverage matrix](phase7-coverage-matrix.md). This journey uses the CLI model and synthetic inference; it is not installed-terminal, live-provider, or crash acceptance. |
| 8: final review and gates | Interim results above apply only to their named revisions. | Independent review, full server and CLI tests, builds, and final checks on the same candidate before local landing. |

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

- [~] Convert foreground input/output persistence, separating read/encoding failures and post-write scheduling failures from storage uncertainty.
- [~] Convert task insertion and terminal persistence; duplicate terminal handling preserves the existing result and wake claim with authoritative evidence.
- [~] Convert completion wake setup, follow-up execution, notification acknowledgement, and callback completion into distinct obligations.
- [x] Preserve interrupted notification handling as pending/claimed for later human handling; do not reset claims, acknowledge prematurely, or automatically replay follow-ups.
- [~] Convert route/model mutations and other production callbacks identified by the producer inventory; record failures before response delivery can be lost.
- [ ] Test each producer's success, ordinary execution failure, safe cancellation, known no-op, and uncertain-write path through actual close/release/resume.
- [x] Verify a response-delivery error alone does not imply uncertain persistence, while mutation evidence survives EOF or canceled transport.
- [ ] Check production constructor wiring, run affected package/interface race tests, and checkpoint the converted producer group.
  **Verification checkpoint — 2026-12-01 (implementation worktree):** `TestPhase4TaskStorageSQLite` passed all four cases (insert lost acknowledgement, insert rollback, finish rollback, duplicate stop callback). `TestPhase4CompletionWakeSQLite` passed all three cases (committed, pre-canceled, commit failed). Both groups passed once normally and three times under `-race`; `go test -race ./internal/taskrun -count=1 -timeout=120s` also passed. These are focused results, not a pass for the whole phase. Completion-wake review is pending, including callback joining, notification state after reload, and absence of automatic replay.

## Phase 5 — Convert workers, descendants, recap, and compaction

**Quit/compaction checkpoint — 2026-12-01:** The last verified `TestIntentionalQuitCancelsCompaction` run reproduced both failures: active summarization did not observe cancellation, and queued compaction kept the conversation owned. Correction `44b2fe84ac6b` passes `TestIntentionalQuitCancelsCompaction` (both cases). In the implementation worktree, `go test -race ./internal/server -run '^(TestIntentionalQuitCancelsCompaction|TestPhase4CompletionWakeSQLite|TestPhase4TaskStorageSQLite)$' -count=3 -timeout=120s` passed. The active-provider case allows the old provider to return **before** reopen: it verifies cancellation and sibling isolation but not reopen while the canceled provider remains stuck. Keep this item open until a fresh owner can reopen before provider return, a late old result cannot overwrite fresh state, and separate uncertain authoritative writes still prevent release.

Objective: make all remaining producer lifetimes and durable obligations follow the same completion rules. Files: internal/server/{prepared_worker,prepared_scheduling,prepared_reload}.go; internal/worker/{host,retirement,accounting_connections,spawn}.go as needed; internal/{recap,compactiongen} implementations; internal/hostsvc/persistence owned adapters. Tests: prepared auxiliary joins, compaction terminal resume, real worker transport, callback barriers, accounting drain, and owned-process Wait.

- [ ] Convert prepared authority and descendant completion; preserve execution diagnostics without allowing ordinary auxiliary errors to masquerade as failed joins.
- [ ] Track callback joining, accounting retirement, process containment, and cleanup separately; keep authority retained until its users actually finish.
- [ ] Preserve bounded worker containment independent of a noncooperative callback and observable owned-process reaping; kill requests do not prove exit.
- [ ] Convert recap and compaction registration, initial reads, inference, partial progress, writeback, and finalization to explicit obligations.
- [ ] Reproduce and correct remaining pre-write false-blocker paths using source evidence plus actual data; do not suppress generic cancellation or unknown errors.
- [~] Test provider failure, queued cancellation, inference cancellation, pre-mutation cancellation after partial candidate progress, real partial commit/lost acknowledgement, and independent write failure.
- [ ] Exercise real transport and production-installed callbacks plus terminal close and replacement resume; include blocked callbacks and failed descendant cleanup as negative controls.
- [ ] Verify every producer in the inventory is converted or explicitly conservative with a documented compatibility reason; remove duplicate latches/classification only when their replacement is tested.
- [ ] Run affected package race suites and independently review lifetime, authority, and persistence boundaries.

## Phase 6 — Coordinate an existing close with ordinary resume

Objective: finish the existing close, then acquire, without rewriting its completion callback or claiming ownership early. Files: internal/server/{coexistence,lifecycle_controls,forced_cutover,resume,resume_gate,terminal_lifetime,launch_receipt,live_recovery}.go and broker closure code; pkg/agentclient lifecycle/session handling; source/clients/cli/internal/ui/{dev_host_reopen,dev_host,contained_recovery}.go where required. Tests: authenticated close/resume overlap, canceled waits, two destinations, journal retry, and genuine blocked drain.

- [~] Implement one exact-owner close completion result covering durable release and required unlock/cleanup; separately represent post-commit cleanup failure.
- [ ] Observe the already-started close through the verified contract from Phase 1; never use mutating LifecycleList as a harmless status probe.
- [ ] Add bounded cancellation-aware waits without lifecycle-wide locks across wait or peer I/O; canceled waiters must not cancel the close or mutate journals.
- [ ] On completed close, attempt normal destination acquisition, initialization, and current/admissible readiness validation.
- [x] Handle another valid acquirer winning the released interval through existing conflict policy; do not promise the selected destination will win.
- [ ] Keep normal destination-specific transfer unchanged when no terminal close is underway; do not add transfer metadata to a captured release callback.
- [ ] Prevent a clean pending close or its wait timeout alone from creating termination consent; preserve existing explicit recovery eligibility for genuinely blocked or uncertain outcomes.
- [ ] Preserve incoming acceptance and receipt cleanup on the release-then-acquire path, including retries and source disappearance; no bulk clearing of unrelated participation.
- [ ] Test repeated requests, concurrent completion, same-conversation serialization, unrelated conversation progress, old peers, stale epochs, closed admission, cleanup/unlock failures, and journal publication uncertainty.
- [ ] Test the client reports waiting, conflict, blocked, or ready accurately and does not replay Chat or silently change destination/consent identity.

## Phase 7 — Diagnostics and full user-journey acceptance

Objective: make every retained blocker explainable and prove ordinary close/reopen without force recovery in the production wiring. Files: broker diagnostic snapshots, internal/server lifecycle diagnostics, internal/failurelog, production constructor tests, process-close probes, agentclient/CLI model integration tests, and effort verification documentation. Tests: privacy, stalled sink/overflow, producer matrix, and integrated authenticated client/server/process journeys.

- [ ] Emit separate categories for unfinished execution, joins/cleanup, required persistence pending, and uncertain persistence, with immutable owner/epoch and real task/operation attribution.
- [ ] Preserve first uncertainty and independent obligations; unknown attribution remains explicit, never inferred from neighboring logs or current ownership.
- [ ] Verify bounded nonblocking diagnostic delivery and loss accounting; overflow, unavailable sinks, and history eviction must not affect completion or readiness.
- [ ] Run the close/reopen matrix for all converted producers and assert no force offer or stop call on every safe-completion case.
- [ ] Run uncertainty and lifetime negative controls through the same production paths; assert original ownership remains protected and destination cannot report ready.
- [x] Exercise an integrated client close/resume journey with authenticated transport, production host construction, relevant real worker processes, restored history, usable fresh binding, and stale-binding refusal.
- [ ] Release and join all test-owned barriers, goroutines, processes, and diagnostic writers; do not equate pending counters or kill signals with completed teardown.
- [ ] Publish a coverage matrix separating SQLite/transport/process/client-model acceptance from installed-terminal, real-provider, platform, and actual crash-recovery qualification.
- [x] Document old-host limits and why already-retained legacy tickets may still require explicit recovery after deploying the fix.

Ordinary-close bridge sandbox follow-up: [bind reproduction and isolated normal/race verification](ordinary-close-bridge-isolation.md).

## Phase 8 — Independent review, exact-revision gates, and local landing

Objective: deliver reviewed, verified systemic behavior without masking baseline failures or modifying live state. Files: final affected production/test files and effort verification notes. Tests: exact-revision full server and CLI suites, focused repeated race tests, affected package/integration race suites, production builds, and whitespace checks.

[Native macOS runner and local evidence](native-qualification.md) (no VM or live-host qualification).

- [ ] Obtain independent review of storage evidence, scope completion races, all producer migrations, actual production wiring, close/resume journal handling, legacy compatibility, and privacy.
- [ ] Resolve findings and rerun their failing probes before broader gates; record changes against the approved specification.
- [ ] Run focused repeated race tests for operation registration/finalization and the complete safe/uncertain close-resume matrix.
- [ ] Run affected package and interface integration race suites, full server and CLI normal suites, and production server/CLI builds sequentially on the final revision; retain commands, exits, and full logs.
- [ ] Investigate failed gates with bounded baseline comparisons; do not call a failing suite green or weaken assertions/timeouts to land. Escalate any unresolved landing exception for explicit approval.
- [ ] Reconcile with current main through delegated Git workflow; verify preserved patches and rerun gates affected by integration on the exact landing candidate.
- [ ] Checkpoint and land locally only after required gates and review; never push without explicit instruction.
- [ ] Verify branch/SHA containment and safely remove the landed worktree when clean; otherwise report its exact path and retained artifacts without force deletion.
- [ ] Report achieved user-visible behavior, verification limits, remaining old-host recovery requirements, and deployment status. No live-host repair, restart, or historical causal claim is implied by landing.
  ### Phase 4 foreground handoff — partial tree on `fd07cb320c62317d7a46cbaccf36d5ada3304a4c`
                      
                      - No checkpoint. Reviewed the inherited diff and both new files; no implementation edits. Disposable fixture SQLite, test servers/loopback only. From the worktree root:
                        - `go -C source/server test -race ./internal/server -run '^(TestForegroundCallbackCloseResume|TestPhase1AssistantPersistence)$' -count=1 -timeout=45s` — exit 1. Only `committed` failed: fresh resume hit `conversation "chat" lock contention: resource temporarily unavailable`. The test calls resume immediately after `w.finish()`; sealing a ticket is not proof of release/unlock. For the Phase 4 clean case, synchronize with actual source teardown as in `TestPhase1TerminalCloseResume/clean`, then assert fresh epoch and stale-writer refusal; do not mask overlap with sleeps or force recovery.
                        - `go -C source/server test -race ./internal/server -run '^TestPreparedForeground(ExecutesAndRetains|StaleNeverExecutes)$' -count=1 -timeout=45s` — exit 0. Full suites not run.
                      - No unsafe release observed in the lost-append-response or independent legacy-error controls: both retained the exact source epoch. This does not cover every foreground write: `RecordTurnContextUsage` still only logs `SaveContextUsage` errors. Establish its obligation policy and test lost acknowledgement through the actual runner before claiming foreground safety.
                      - Encoding failure (no append) and refused scheduling (assistant append committed) both leave `JoinRequiredHandoff` open with no retained completion handle. The tests assert indefinite blocking, not that policy requires it. Decide separately whether the undelivered output and the refused downstream schedule must survive this turn; if required, identify the settlement path, otherwise test safe release without clearing independent uncertainty. Phase 4 remains partial.
