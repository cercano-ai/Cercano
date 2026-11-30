# Reliable close and resume through explicit operation outcomes

## Status and purpose

Specification approved by the user in conversation. The architectural choices below were agreed in conversation; this document is the requirements anchor for the implementation plan. Implementation remains subject to plan approval.

The user-visible goal is to make forced resume exceptional. Ordinary completion, failed inference, safe cancellation, and completed background work must permit close followed by ordinary resume without terminating the source host. This is not a promise that crashes or genuinely unknown write outcomes never require explicit recovery.

## Problem

The system currently combines several distinct facts in generic errors and retained persistence tickets: execution failed; a write outcome is uncertain; a callback has not joined; descendant cleanup failed; or a required notification remains pending. Producers have accumulated special cases for cancellation and proven no-ops, but other paths can still interpret an ordinary failure as durable uncertainty.

Terminal close closes admission and reserves a drain. Retained work prevents durable release. A later forced relinquish can reject the existing terminal-drain reservation before assessing how the close could finish. This makes an upstream classification mistake appear to the user as a recurring need to force resume.

Read-only source audits for this effort covered broker admission and diagnostics; storage mutation boundaries; foreground persistence; task execution and completion notifications; prepared workers and descendant joins; recap and compaction; terminal lifetime; resume, relinquish, journals, and recovery. They found remaining classification risks around initial reads, encoding, post-write scheduling, and cleanup. These are source findings to reproduce during implementation, not newly executed tests or proof of any historical incident's cause. Earlier incident logs do not establish the write phase of every retained ticket.

## Goals

An operation has explicit, independent execution, persistence, and lifetime outcomes. The component with direct knowledge supplies the evidence; generic errors do not substitute for that evidence.

Every in-scope producer uses the shared outcome contract. The scope includes foreground turns, delegated task insertion and terminal persistence, completion notification handling, prepared worker callbacks, descendant completion, recap, and compaction. Fixing one producer while leaving equivalent accounting paths unaudited does not satisfy the effort.

A conversation already closing follows one release path. Ordinary resume waits within a bounded request budget for that release, then attempts acquisition on the selected destination. A close reservation alone is not grounds for termination consent.

Known, safely completed operations cease blocking ownership release even if their execution failed. Genuine persistence uncertainty, unjoined users of authority, and unresolved required cleanup continue to block unsafe release.

Tests establish the full journey from producer outcome through terminal close, durable release, fresh-owner resume, and usable restored binding. Lower-level tests supplement that journey rather than substitute for it.

## Non-goals

This effort does not introduce a general automatic reconciler for uncertain writes. Existing explicit, authenticated recovery remains subject to its safety and consent rules.

It does not erase existing live tickets, rewrite production databases, repair old journal files, stop user hosts, or infer old write outcomes from missing logs. A new binary cannot reconstruct evidence that an old host did not retain.

It does not change notification retry policy, replay chat automatically, broaden termination eligibility, remove legacy protocol support, or redesign the generation launcher. It does not promise to fix every unrelated startup-test failure.

No new persistent operation journal or schema migration is assumed by this design. Existing durable records remain authoritative. If correctness requires new durable schema or a protocol compatibility change beyond existing capabilities, that is a design change to surface before implementation, not an incidental migration.

## Outcome contract

### Execution outcome

Execution can complete, fail, or be canceled. Preserve the original error for callers and diagnostics. None of these outcomes alone proves whether writes happened or whether authority is safe to release.

### Persistence evidence

For each durable obligation, distinguish no mutation entered, acknowledged committed write, authoritative no-op, proven rollback, and uncertain outcome. These are conceptual requirements, not prescribed Go type names.

Only the storage boundary may establish transaction and mutation evidence. A cancellation error, a missing row, elapsed time, EOF, or a caller's claim that no write was intended is not proof of rollback or non-entry. Failed rollback or ambiguous commit acknowledgement is uncertain. A no-op must be established under the required ownership validation, not inferred from a zero row count alone.

Successful earlier writes followed by a later execution failure are known partial progress, not automatically uncertain. Conversely, one successful write cannot erase a different uncertain write. Multiple failures and independent obligations must remain represented; a first-error latch is insufficient as the authoritative completion model.

Known outcome does not necessarily mean a required obligation is fulfilled. A rolled-back required write may still need retry or a defined terminal disposition. Existing pending-and-claimed task notification semantics remain intact: safely abandoning an interrupted automatic acknowledgement must not acknowledge the notification, reset its claim, or silently start another automatic follow-up.

### Lifetime outcome

Track execution, callbacks, descendant work, accounting retirement, and required cleanup separately from write uncertainty. Registration and finalization must prevent a new authority user from appearing after the operation is declared complete.

A scope may finish only after every authority user has joined and every required obligation has a safe disposition. Unjoined callbacks remain blockers even when all known writes completed. Worker containment must not wait indefinitely for a noncooperative callback, but containment alone does not authorize releasing that callback's ownership authority.

### Shared operation scope

Introduce one shared operation scope carrying immutable admitted conversation, owner, and epoch identity; operation attribution where available; registered child obligations; persistence evidence; and completion state. Integrate it with broker accounting instead of creating a second competing authority system.

The broker remains responsible for enforcing admission and completion. The scope supplies evidence and aggregates obligations; it cannot grant ownership, reopen fenced admission, or bypass durable ownership checks. Unknown legacy outcomes remain conservative until their producer is converted.

Finalize once, with concurrency-safe registration and joining. Duplicate finalization or late completion cannot reopen work, overwrite uncertainty, resurrect a completed scope, or release a replacement epoch's ticket. Detailed bookkeeping must be reclaimed after completion; diagnostic histories remain bounded and are not correctness dependencies.

## Ownership lifecycle

Keep durable ownership, local readiness, admission, terminal connection lifetime, operation accounting, journal receipts, and process exclusion as distinct facts. A historical receipt does not grant current ownership or readiness.

Ordinary close proceeds through admission closure, accepted-work completion, durable release, and the existing lock-release/cleanup obligations. Specify the precise completion point used by resume so a released row alone is not mistaken for complete local teardown. Post-commit unlock or cleanup failure remains separately visible and conservative.

When resume encounters a terminal drain already in progress, do not replace or modify its captured release action. Observe completion with a bounded, cancellation-aware wait. Do not hold a lifecycle-wide lock across that wait or peer calls. Once the close finishes, the selected destination attempts normal acquisition and initialization. Report success only after exact current ownership and admissible readiness are established.

There may be a brief unowned interval. Another valid acquirer can win; the selected destination must then report or follow the existing ownership-conflict policy, not steal ownership or claim success. A canceled waiter does not cancel the accepted close, mutate its journal, or grant termination authority. Timeout must produce an actionable pending/blocked result rather than imply that the old host is dead.

Normal destination-specific cooperative transfer remains distinct when no close is already underway. Existing forced-transfer and recovery policies remain available for their established eligible failures; a clean pending drain must not be converted into a force-recovery offer solely because a wait expires.

Preserve exact source/destination identities, conversation and epoch checks, authentication, launch exclusion, writer-absence verification, single-use recovery consent, and exact journal/receipt reconciliation. Preserve point-in-time readiness checks at authoritative transitions; apparent duplicate checks must not be removed without proving equivalent behavior under concurrent transitions.

## Compatibility and deployment constraints

Convert producers incrementally behind conservative adapters. Existing typed pre-entry refusal and no-op behavior must remain correct throughout migration; remove special cases only after equivalent shared-contract coverage exists. Wrapped or joined failures must not acquire safe-refusal proof accidentally.

Old peers and custom storage adapters do not gain safety exemptions merely by returning a familiar error. Preserve existing legacy fallback and refusal behavior unless positive evidence supports the new path. Do not reintroduce dependency on mutating lifecycle listing as an allegedly read-only probe.

New code does not automatically repair old in-memory blockers. Verification and release notes must distinguish new-host behavior, old-host compatibility, and any remaining explicit recovery requirement. Production-state repair or process termination requires separate authorization.

## Diagnostics and user experience

Every retained blocker must identify its category, original owner/epoch, producer, relevant task/operation identity when known, and the known persistence boundary or unfinished lifetime obligation. Unknown is explicit; attribution is never invented from current ownership or nearby timestamps.

Expose enough information to distinguish safely waiting for work, failed cleanup, required persistence pending, and uncertain persistence. Preserve the first uncertainty evidence while allowing independent obligations to be diagnosed. Do not include prompt contents, tool payloads, credentials, raw database values, or unfiltered errors.

Diagnostic delivery remains bounded and nonblocking with visible loss accounting. Dropped events, full queues, or history eviction cannot alter release decisions or be used as evidence that writes succeeded.

The client distinguishes closing/waiting, acquisition conflict, unresolved blocker, and ready state. It never labels transport repair as ownership transfer, automatically replays a submitted message, or reports ready before validation.

## Acceptance criteria

For normal completion, ordinary provider failure, inference cancellation, cancellation proven before mutation, and authoritative duplicate/no-op outcomes: accepted work joins, required durable obligations settle, terminal close releases ownership, and a fresh destination resumes without force consent or host termination.

Exercise foreground, task execution, completion notification, prepared callbacks/descendants, recap, and compaction. Verify preserved transcript/checkpoint/task state, intended pending-notification policy, fresh owner epoch, stale-writer rejection, and absence of residual work tickets.

Exercise close overlapping resume, repeated resume, two competing destinations, concurrent completion, canceled waiters, and bounded waits. Verify one release action, no double commit, no journal mutation by canceled waiters, no global cross-conversation blockage, and no ready response for fenced admission.

Negative controls include uncertain statement/commit outcomes, actual commit followed by lost acknowledgement, independent write failure beside safe cancellation, failed rollback, blocked callback, failed descendant cleanup, incomplete accounting drain, unlock failure, and cleanup failure. These must retain the appropriate blocker and refuse unsafe acquisition. A post-commit injected error is explicitly not a crash-recovery test.

Use deterministic barriers rather than sleeps as proof of ordering. Include real SQLite mutation paths and real worker/host transport and owned-process teardown where those boundaries are relevant. Include an integrated client close/resume journey; explicitly document whether it is model-level, process-level, or installed-terminal coverage. Synthetic providers are acceptable for deterministic failure injection, but are not external-provider acceptance.

Require focused repeated race tests, affected package and interface integration tests, full server and CLI suites, production builds, and independent review of safety boundaries and production wiring. Preserve failing evidence and investigate baseline failures rather than masking them with increased timeouts or claiming a green full suite. No full-suite race or platform qualification claim without those executions.

## Approved decisions

### Shared operation scope alongside storage outcomes

Chosen: standardized storage outcomes plus a shared operation scope. Storage-only normalization is smaller but leaves lifecycle completion and multi-write aggregation scattered among producers. The user approved the broader contract, introduced incrementally.

| Axis | Storage outcomes only | Storage outcomes plus shared scope |
|---|---|---|
| Scope | Mutation APIs and caller interpretation | Mutation evidence plus producer lifetime and obligation accounting |
| Complexity | Smaller first change; distributed aggregation remains | Larger migration; one completion contract |
| Risk | Execution/cleanup conflation remains | Aggregation needs strong concurrency and negative tests |
| Outcome | Partial reduction of false blockers | Addresses the recurring producer/accounting mismatch |
| Migration | Separate producer fixes remain necessary | Conservative adapters permit incremental conversion |

### Finish an existing close before acquisition

Chosen: finish release, then acquire. The user accepted the short unowned interval and possible acquisition conflict. Do not rewrite a pending close into a destination-specific transfer.

| Axis | Finish close, then acquire | Convert close into transfer |
|---|---|---|
| Complexity | One close completion path | Must safely replace pending completion behavior |
| Destination | Must win normal acquisition | Destination reserved by transfer |
| Concurrency | Competing acquirers handled by durable ownership | Additional conflict rules during conversion |
| Crash/retry burden | Existing release/acquisition boundaries | Additional conversion states and receipts |
| Uncertainty | Still blocks unsafe release | Still blocks unsafe transfer |

### Preserve explicit recovery in this effort

Chosen: eliminate false blockers and coordinate close/resume while retaining existing explicit recovery for genuine uncertainty. Record evidence useful for future reconciliation, but do not add a general reconciler now. The user's acceptance was explicitly grounded in eliminating routine force resumes, not merely improving internal code.

| Axis | Existing explicit recovery | Automatic reconciliation now |
|---|---|---|
| Scope | Outcome contracts, accounting, close/resume | Also per-operation durable reconciliation rules |
| Safety | Preserve established conservative boundary | Requires proof for each operation and partial-write combination |
| Old tickets | Cannot reconstruct missing evidence | Still cannot safely resolve tickets without evidence |
| Delivery | Smaller verifiable systemic change | Broader implementation and crash-recovery testing |

## Definition of done

Routine close and reopen succeeds across the producer and failure matrix without force recovery. Genuine uncertainty and unfinished authority use remain fenced, with actionable diagnostics. Production construction paths use the new contract, obsolete overlapping accounting is removed after migration, compatibility limits are documented, and verification results are tied to the exact reviewed and landed revision. Historical incident causation is not claimed unless independently established.
