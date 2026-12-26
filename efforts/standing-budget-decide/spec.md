# Standing `budget_decide` Capability

## Problem / Motivation

Today a parent conversation can only decide a child's budget-extension request at
a turn boundary. The flow is: the child drains its loop at a safe point, commits
a safe pause, and blocks; the host notifies the parent's task manager; when the
parent's turn ends and it goes idle, `tryTaskCompletionWake` claims the review
batch, mints a private `budget_decide` tool, and injects the child's evidence
into a wake turn. Only in that wake turn can the parent model approve or decline.

This has two costs observed in production:

- **A busy parent is stalled from its child's perspective.** While the parent is
  mid-turn, a paused child waits for the entire current turn to finish. On
  2026-12-24 a recon child sat idle for ~10.5 minutes (09:53:06 → 10:03:32)
  while its parent continued unrelated work and had no way to release it.
- **A parent blocked in `task_wait` is the worst case.** `task_wait` is a
  voluntary yield point but is not woken by budget pauses (`PendingBudgetReviews`
  is a non-consuming predicate, not a completed-sibling result). A parent that
  dispatched a child and then waits on it hits the wait timeout while the child
  sits paused — neither can make progress until the wait expires and the turn
  ends.

Commit `9ca8e4cd0` (bounded re-offer, up to `maxReviewOffers = 3`, re-arm on
failed owned wakes) made the turn-boundary path robust. But it did not remove
the boundary itself. The fix: let the parent decide while its turn is still
live.

## Goals

- A **standing `budget_decide` capability** exists in the main-chat toolset
  whenever the parent conversation has pending budget-extension requests from
  its own children, so the parent can approve or decline mid-turn.
- Calling `budget_decide` with **no arguments lists** the pending requests with
  their (untrusted, capped) evidence JSON; calling it with the full argument set
  decides one request.
- The wake-turn path keeps working unchanged in behavior (idle parents still
  get a review turn), but the review tool it offers is the **same standing
  capability** — one tool, one schema, one decision implementation.
- Mid-turn decisions resume the paused child immediately (ledger decision
  delivered on the child's resume channel), without waiting for the turn to end.
- The policy text (`BudgetReviewInstructions`) lives in the tool description,
  so the review policy is available wherever and whenever the tool is present.

## Non-Goals

- Granting the parent any new tools, permissions, or child scope — review
  grants nothing beyond the budget decision itself.
- Letting the standing tool see or decide requests outside its authority:
  immediate parent's own children only (same scope rule as the wake path).
- Changing safe-pause mechanics, the ledger, the lifetime ceiling, or the
  bounded re-offer semantics.
- Removing or weakening the ownership resolution (`m.ownership`) — mid-turn
  authority is constructed by re-resolving the prepared owner at execution
  time, not by trusting the model's claim.

## Constraints

- **Untrusted evidence.** Child-supplied evidence is data, never instructions
  or grants. Existing 4096-byte per-request cap (`maxBudgetEvidenceBytes`)
  and the "Untrusted child budget evidence" marker are retained.
- **Decision idempotence.** The ledger applies a decision exactly once under
  its mutex; a mid-turn decision and a wake decision cannot double-grant.
- **Turn-lease integrity.** The standing tool must not require the wake turn's
  turn lease; it executes within the caller's live turn. `decide`'s existing
  re-resolution of ownership must be satisfied by a context constructed at
  tool-execution time (prepared owner re-resolved via the server's ownership
  registry, mirroring `resolvePreparedTaskOwner`).
- **Worker-mode fence.** Budget reviews require `execution_mode: in_process`
  (as today — `EnableBudgetReviews` refuses worker mode). The standing tool is
  absent otherwise.
- **No prompt noise when idle.** The tool's presence is conditional on pending
  requests; when nothing is pending, the toolset is unchanged.
- **Wake-path behavior preserved.** The bounded re-offer (3 misses → decline as
  `review_undecided`), failed-owned-wake-as-miss, and supersession/cancellation
  no-re-arm semantics from `9ca8e4cd0` must keep their committed behavior,
  pinned by the existing tests (`stale_budget_pickup_test.go`,
  `budget_review_test.go`, `task_subscription_test.go`, etc.).

## Decisions

All three forks were surfaced and approved sequentially in conversation before
this spec was written.

### D1 — One tool or two (standing vs. wake-minted)

**Chosen: unify — one standing `budget_decide` capability owns the name
everywhere; the wake path stops minting its own tool.**

| | Unify: one standing `budget_decide` | Parallel: standing tool with a distinct name |
|---|---|---|
| Mechanism | Standing capability owns the name everywhere. Wake turn stops minting its own tool and stops registering into the per-turn registry; it keeps injecting evidence and instructions. End-of-turn miss accounting moves from the minted tool's `Finalize` into the wake-turn completion path in `task_completion.go`, which already holds the claimed batch | Wake path stays exactly as committed. A new always-registered tool (e.g. `decide_budget`) handles mid-turn decisions; in wake turns the model sees both tools |
| Cost | Moderate refactor of the freshly-fixed wake path; its tests rework to the new seam | Small — one capability plus one enumeration export |
| Risk | Regressing the bounded re-offer machinery; bounded by existing tests pinning the behavior | Permanent dual naming for one decision; model confusion when both tools appear in a wake turn; two schemas to keep in sync |
| Reward | One name, one schema, one decision implementation; no collision | Zero risk to the wake path |

Rationale: the reconnaissance confirmed the collision is structural — the
wake-minted tool and a same-named standing tool register into the same per-turn
registry and collide by name in wake turns. The miss-accounting move lands in
code that already knows the claimed batch. Unification is the correct
end-state; the parallel option ships two names for one concept forever.

### D2 — Availability surface

**Chosen: present only while requests are pending.**

| | Always present | Present only while requests pending |
|---|---|---|
| Mechanism | Standing capability registered once at startup; visible in every main-chat turn like `task_inspect` | Same registration, but toolset assembly skips the tool when the calling conversation has no pending budget requests |
| Prompt cost | Policy-rich description in every turn of every conversation, though requests are rare | Description appears only in turns where a child is actually paused; absence signals "nothing pending" |
| Implementation cost | None beyond the capability itself | A conditional-presence hook: per-turn toolset assembly consults the task manager for the calling conversation (conversation ID already on the tool call) |
| Risk | Prompt noise; occasional spurious calls with nothing pending | A tool appearing mid-conversation when a child pauses; the wake-turn evidence and instructions already teach the model what it is |

Rationale: budget requests are rare fleet-wide (a handful per day); the
policy-heavy description is too large to justify in every prompt; the tool's
arrival is itself a useful signal to the parent model. Per-turn toolset
reassembly (confirmed: the catalog is rebuilt every loop iteration from the
capability registry) makes conditional presence mechanically supported.

### D3 — Request enumeration

**Chosen: list on empty call — one tool.**

| | List on empty call (one tool) | Separate listing tool |
|---|---|---|
| Mechanism | `budget_decide` with no arguments returns pending requests with evidence JSON (same capped `{TaskID, Request}` shape the wake path uses). With `task_id`, `request_id`, `approve`, `reason` it decides. Schema rule: either no args or all four, rejected otherwise | A second capability (e.g. `budget_requests`) lists pending requests; `budget_decide` keeps its strict all-args schema |
| Implementation cost | One capability; schema validation gains an all-or-nothing branch | Two capabilities; the listing tool also needs the conditional-presence hook and grants wherever `budget_decide` is |
| Model behavior | Self-describing: model calls empty to orient, then decides; wake turn already hands it IDs, so listing is a fallback there | Strict decide schema, but two tools for one decision |
| Risk | Occasional partial-argument calls; a clear validation error steers the model | Prompt bloat while pending; registration/grants for two capabilities |

Rationale: one tool is self-describing and self-sufficient; the
all-or-nothing validation branch is a few lines with a helpful error message.

## Background Facts (from reconnaissance and prior verification)

- The model tool catalog is rebuilt per loop iteration from the capability
  registry, filtered by the active profile — so conditional presence and
  mid-conversation tool arrival are mechanically supported today.
- The wake-minted `budget_decisionTool` rides on the per-turn request
  (`BudgetReview` field), is registered into a fresh per-turn registry, and
  receives policy text as system-prompt instructions; a standing same-named
  tool would collide with it in wake turns (basis for D1).
- A normal main-chat turn context does not carry the prepared-task authority
  key; the existing `decide` path would fail `ErrAdmissionStale` if called
  directly with a live turn context. The standing capability must re-resolve
  the prepared owner at execution time from the server's ownership registry
  (the same primitives `resolvePreparedTaskOwner` uses), which the
  reconnaissance confirmed is feasible with existing primitives — plumbing,
  not a new trust boundary.
- No exported enumeration of pending requests exists today beyond the boolean
  `PendingBudgetReviews(parent)`; the design adds one (basis for D3's listing
  payload), reusing the wake path's capped `{TaskID, Request}` evidence shape.
- `claimCompletionBatch`/`tryTaskCompletionWake` in
  `source/server/internal/server/task_completion.go` own the wake-turn flow,
  including the review claim (`BindBudgetReviewer` → `ClaimBudgetReview`),
  the `currentBudgetDecision` wrapper, and the re-arm evaluation
  (`(current() || failedWake) && ((success && len(notices) == 64) ||
  (canReview && m.PendingBudgetReviews(parent)))`).
- `BudgetReviewer.decide` (`source/server/internal/taskrun/extensions.go`)
  re-resolves ownership, admits broker persistence work, applies the ledger
  decision exactly once under `m.mu`, and delivers the resume/decline on the
  child execution's `ready` channel.
- Miss accounting currently hangs on the minted tool's `Finalize`
  (`budget_review.go`): below `maxReviewOffers` (3) it records a miss and
  resets the offer flag; at the limit it declines as `review_undecided`.
  Under unification this accounting moves to the wake-turn completion path,
  which already holds the claimed batch; explicit declines stay immediate and
  clear attempt state; `decide()` clears the attempt counter on success.
