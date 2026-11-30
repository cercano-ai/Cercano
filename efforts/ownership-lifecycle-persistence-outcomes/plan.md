# Reliable Close and Resume

Implement the approved spec.md. Success means routine close and reopen without force recovery, not merely fewer error messages. Preserve genuine uncertainty and unfinished authority users. Work in an isolated feature worktree, checkpoint explicit effort files, never push or operate on live hosts/databases without separate authorization. Use disposable stores and test-owned processes. All tasks start pending; source-audit findings are not substitutes for failing probes. Record exact revisions, commands, exit codes, fixture boundaries, and skipped tests in effort verification notes during execution.

## Phase 1 — Establish the producer and lifecycle baseline

Objective: make the acceptance matrix and actual production wiring executable before changing behavior. Files: internal/broker/admission.go, internal/server/{foreground,retained_work,prepared_worker,prepared_scheduling,task_completion,coexistence,forced_cutover,resume,terminal_lifetime}.go; internal/conversation mutation paths; internal/taskrun/manager.go; internal/{recap,compactiongen}/owned_schedule.go; existing lifecycle/worker tests. Paths are relative to source/server unless specified. Tests: minimal false-blocker reproductions and genuine-uncertainty controls using disposable SQLite, followed by production-wired close/resume fixtures.

- [ ] Read repository instructions and execution/verification protocols; create the effort worktree and record starting revision and unrelated status without altering it.
- [ ] Refresh the producer inventory against that revision; map each admitted ticket to execution, writes, callbacks, descendants, finalization, and its production constructor.
- [ ] Enumerate durable obligations and their existing failure policy, including notification pending/claimed state and task first-terminal-result behavior.
- [ ] Record lifecycle transition ownership, lock order, journal publication, exact epoch checks, release commit, OS unlock, cleanup, and response boundaries.
- [ ] Reproduce each proposed behavioral correction with the smallest failing probe before production edits; explicitly mark audit hypotheses that do not reproduce.
- [ ] Build a reusable real-SQLite close/resume harness with deterministic producer and cleanup barriers; assert durable state, exact epoch, tickets, and stale-writer refusal.
- [ ] Inventory the existing wire contract for observing an already-started close. Prove whether it can distinguish pending clean drain, failed obligations, complete teardown, and legacy absence without mutating launch state.
  - [ ] If this cannot be represented safely with existing capabilities, stop and present the required protocol design amendment; do not guess from generic busy strings or silently add an incompatible protocol/schema change.
- [ ] Capture baseline full-suite failures separately from reproductions; retain logs without attributing failures to load or the feature without evidence.

## Phase 2 — Define storage evidence and shared operation accounting

Objective: establish one completion contract without creating another ownership authority. Files: internal/broker admission/outcome code, internal/hostsvc/persistence/outcome.go and adapters, internal/conversation outcome types and ownership_fence.go; focused new contract tests beside those packages. Tests: multiple obligations, concurrent registration/finalization, stale epochs, independently uncertain writes, rollback/commit evidence, and legacy adapters.

- [ ] Define typed storage evidence for non-entry, acknowledged commit, authoritative no-op, proven rollback, and unknown outcome; preserve ordinary error identity separately.
- [ ] Define which required obligations may be safely abandoned versus remain pending after a known rollback or refusal; preserve existing business semantics.
- [ ] Implement the shared operation scope with immutable admitted identity, registered work/descendants, persistence obligations, lifetime state, and once-only finalization integrated with broker tickets.
- [ ] Enforce monotonic uncertainty and preserve multiple independent unresolved obligations; a later success or cancellation must not clear an earlier unknown write.
- [ ] Close registration atomically with finalization; prevent late callbacks, duplicate completion, or replacement epochs from resurrecting or completing the wrong work.
- [ ] Provide conservative adapters for unconverted producers and legacy stores. Keep existing proven-refusal behavior until equivalent evidence is established.
- [ ] Bound diagnostic snapshots and reclaim settled bookkeeping without truncating authoritative unresolved accounting.
- [ ] Test contention and lock ordering under race detection, including registration versus finalize and callback completion versus terminal close.
- [ ] Independently review the contract and concurrency invariants before converting all producers; resolve findings within the approved design.

## Phase 3 — Establish evidence at the actual storage boundaries

Objective: stop deriving write outcomes from generic errors. Files: internal/conversation/{store,tasks,ownership_fence,dispatch_event,chat_route,dead_owner}.go and actual corresponding files discovered in Phase 1; internal/hostsvc/persistence mutation adapters. Tests: real SQLite statement/transaction paths, exact refusal/no-op proofs, rollback, commit, and lost acknowledgement.

- [ ] Instrument transaction and mutation entry, statement execution, rollback, and commit at authoritative boundaries for every in-scope mutation.
- [ ] Distinguish validation, initial reads, encoding, ownership refusal, and pre-entry cancellation from entered mutations; never broaden a safe proof by searching arbitrary joined errors.
- [ ] Preserve owner/store/epoch checks and task first-terminal-result semantics when establishing authoritative no-op evidence.
- [ ] Account for multiple writes and committed partial progress within one operation; keep required downstream obligations explicit.
- [ ] Preserve conservative handling when rollback or commit cannot be proven; successful test inspection of durable data must not act as production reconciliation.
- [ ] Add statement-abort, actual committed-save/lost-acknowledgement, independent write failure, wrapped/joined refusal, and unknown-adapter controls.
- [ ] Exercise cancellation during storage where a deterministic driver seam exists; document unsupported fault-injection boundaries rather than claiming full timing coverage.
- [ ] Run repeated storage/outcome race tests and verify no schema migration or live database access was introduced.

## Phase 4 — Convert foreground and task completion producers

Objective: use the shared scope for foreground work, task launch/termination, and completion notifications without changing retry or acknowledgement policy. Files: internal/server/{foreground,retained_work,task_completion,session_model}.go; internal/taskrun/manager.go; internal/hostsvc/persistence/persistence.go and tool/task adapters; real_completion_close_test.go and worker_persistence_drain_test.go. Tests: real mutation and completion paths through terminal release and fresh-owner resume.

- [ ] Convert foreground input/output persistence, separating read/encoding failures and post-write scheduling failures from storage uncertainty.
- [ ] Convert task insertion and terminal persistence; duplicate terminal handling preserves the existing result and wake claim with authoritative evidence.
- [ ] Convert completion wake setup, follow-up execution, notification acknowledgement, and callback completion into distinct obligations.
- [ ] Preserve interrupted notification handling as pending/claimed for later human handling; do not reset claims, acknowledge prematurely, or automatically replay follow-ups.
- [ ] Convert route/model mutations and other production callbacks identified by the producer inventory; record failures before response delivery can be lost.
- [ ] Test each producer's success, ordinary execution failure, safe cancellation, known no-op, and uncertain-write path through actual close/release/resume.
- [ ] Verify a response-delivery error alone does not imply uncertain persistence, while mutation evidence survives EOF or canceled transport.
- [ ] Check production constructor wiring, run affected package/interface race tests, and checkpoint the converted producer group.

## Phase 5 — Convert workers, descendants, recap, and compaction

Objective: make all remaining producer lifetimes and durable obligations follow the same completion rules. Files: internal/server/{prepared_worker,prepared_scheduling,prepared_reload}.go; internal/worker/{host,retirement,accounting_connections,spawn}.go as needed; internal/{recap,compactiongen} implementations; internal/hostsvc/persistence owned adapters. Tests: prepared auxiliary joins, compaction terminal resume, real worker transport, callback barriers, accounting drain, and owned-process Wait.

- [ ] Convert prepared authority and descendant completion; preserve execution diagnostics without allowing ordinary auxiliary errors to masquerade as failed joins.
- [ ] Track callback joining, accounting retirement, process containment, and cleanup separately; keep authority retained until its users actually finish.
- [ ] Preserve bounded worker containment independent of a noncooperative callback and observable owned-process reaping; kill requests do not prove exit.
- [ ] Convert recap and compaction registration, initial reads, inference, partial progress, writeback, and finalization to explicit obligations.
- [ ] Reproduce and correct remaining pre-write false-blocker paths using source evidence plus actual data; do not suppress generic cancellation or unknown errors.
- [ ] Test provider failure, queued cancellation, inference cancellation, pre-mutation cancellation after partial candidate progress, real partial commit/lost acknowledgement, and independent write failure.
- [ ] Exercise real transport and production-installed callbacks plus terminal close and replacement resume; include blocked callbacks and failed descendant cleanup as negative controls.
- [ ] Verify every producer in the inventory is converted or explicitly conservative with a documented compatibility reason; remove duplicate latches/classification only when their replacement is tested.
- [ ] Run affected package race suites and independently review lifetime, authority, and persistence boundaries.

## Phase 6 — Coordinate an existing close with ordinary resume

Objective: finish the existing close, then acquire, without rewriting its completion callback or claiming ownership early. Files: internal/server/{coexistence,lifecycle_controls,forced_cutover,resume,resume_gate,terminal_lifetime,launch_receipt,live_recovery}.go and broker closure code; pkg/agentclient lifecycle/session handling; source/clients/cli/internal/ui/{dev_host_reopen,dev_host,contained_recovery}.go where required. Tests: authenticated close/resume overlap, canceled waits, two destinations, journal retry, and genuine blocked drain.

- [ ] Implement one exact-owner close completion result covering durable release and required unlock/cleanup; separately represent post-commit cleanup failure.
- [ ] Observe the already-started close through the verified contract from Phase 1; never use mutating LifecycleList as a harmless status probe.
- [ ] Add bounded cancellation-aware waits without lifecycle-wide locks across wait or peer I/O; canceled waiters must not cancel the close or mutate journals.
- [ ] On completed close, attempt normal destination acquisition, initialization, and current/admissible readiness validation.
- [ ] Handle another valid acquirer winning the released interval through existing conflict policy; do not promise the selected destination will win.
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
- [ ] Exercise an integrated client close/resume journey with authenticated transport, production host construction, relevant real worker processes, restored history, usable fresh binding, and stale-binding refusal.
- [ ] Release and join all test-owned barriers, goroutines, processes, and diagnostic writers; do not equate pending counters or kill signals with completed teardown.
- [ ] Publish a coverage matrix separating SQLite/transport/process/client-model acceptance from installed-terminal, real-provider, platform, and actual crash-recovery qualification.
- [ ] Document old-host limits and why already-retained legacy tickets may still require explicit recovery after deploying the fix.

## Phase 8 — Independent review, exact-revision gates, and local landing

Objective: deliver reviewed, verified systemic behavior without masking baseline failures or modifying live state. Files: final affected production/test files and effort verification notes. Tests: exact-revision full server and CLI suites, focused repeated race tests, affected package/integration race suites, production builds, and whitespace checks.

- [ ] Obtain independent review of storage evidence, scope completion races, all producer migrations, actual production wiring, close/resume journal handling, legacy compatibility, and privacy.
- [ ] Resolve findings and rerun their failing probes before broader gates; record changes against the approved specification.
- [ ] Run focused repeated race tests for operation registration/finalization and the complete safe/uncertain close-resume matrix.
- [ ] Run affected package and interface integration race suites, full server and CLI normal suites, and production server/CLI builds sequentially on the final revision; retain commands, exits, and full logs.
- [ ] Investigate failed gates with bounded baseline comparisons; do not call a failing suite green or weaken assertions/timeouts to land. Escalate any unresolved landing exception for explicit approval.
- [ ] Reconcile with current main through delegated Git workflow; verify preserved patches and rerun gates affected by integration on the exact landing candidate.
- [ ] Checkpoint and land locally only after required gates and review; never push without explicit instruction.
- [ ] Verify branch/SHA containment and safely remove the landed worktree when clean; otherwise report its exact path and retained artifacts without force deletion.
- [ ] Report achieved user-visible behavior, verification limits, remaining old-host recovery requirements, and deployment status. No live-host repair, restart, or historical causal claim is implied by landing.
