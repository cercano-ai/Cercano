# Standing `budget_decide` Capability

Replace the wake-only budget review tool with one standing capability: present
in a main-chat turn whenever that conversation has pending budget-extension
requests, callable mid-turn, listing pending requests on an empty call, and
unified with the wake-turn review path per `spec.md`.

## Phase 1 — Pending-request enumeration in `taskrun`

Objective: export a bounded, parent-scoped listing of pending budget requests
so both the standing tool and the wake path can consume it. Reuse the wake
path's evidence shape and the 4096-byte per-request evidence cap
(`maxBudgetEvidenceBytes`).

Files: `source/server/internal/taskrun/budget_review.go` (or a new
`budget_requests.go` in the same package), plus its test file.

Tests: new unit tests — enumeration matches `PendingBudgetReviews` (non-empty
iff true, for the same parent), excludes foreign parents and fenced/stopped
executions, respects the 16-id cap with deterministic sort, evidence is the
already-truncated stored text (no re-marshalling surprises), empty when none.

- [x] Add an exported pending-request item type (`TaskID`, `RequestID`,
      dimensions, evidence) mirroring the wake path's internal
      `{TaskID, Request}` shape
- [x] Add `Manager.PendingBudgetRequests(parent)` returning the bounded,
      sorted listing under `m.mu`
- [x] Unit tests for parity with `PendingBudgetReviews`, scoping, fencing,
      stop, cap, and empty case

## Phase 2 — Standing capability with conditional presence

Objective: a standing `budget_decide` capability in the main-chat toolset,
present only while the calling conversation has pending requests. The
capability carries the review policy in its description, lists on empty call,
decides on the full argument set, and constructs its authority at execution
time rather than inheriting the wake turn's context.

Files: the capability itself in
`source/server/internal/capabilities/builtins/` (or the server package where
task tools live — follow the existing home of `task_inspect`-style tools),
`source/server/internal/taskrun/budget_review.go` (`BudgetReviewInstructions`
moved into the description), the toolset assembly site that filters the
capability registry per turn, and `source/server/internal/server/task_completion.go`
(`resolvePreparedTaskOwner`-style authority resolution to reuse).

Tests: capability unit tests (empty-call listing shape; all-or-nothing schema
validation with a helpful error on partial args; decision path calls
`BudgetReviewer.decide` exactly once; scope rejection for out-of-scope
task/request IDs; no-pending clean result) and an assembly test (tool absent
when no pending requests, present when pending, absent in worker mode).

- [x] Implement the standing capability: name `budget_decide`, schema = either
      no arguments or all of `task_id`, `request_id`, `approve`, `reason`
      (reason non-empty, ≤1024 bytes)
- [x] Empty-call branch returns the pending listing from
      `PendingBudgetRequests` with the "Untrusted child budget evidence"
      framing
- [x] Decision branch re-resolves the prepared owner at execution time from
      the server's ownership registry (mirror `resolvePreparedTaskOwner`), then
      calls `BudgetReviewer.decide`; do not trust the model's claimed parent
- [x] Move `BudgetReviewInstructions` policy text into the tool description
- [x] Conditional-presence hook: per-turn toolset assembly includes the tool
      only when budget reviews are enabled, execution mode is in-process, and
      the calling conversation has pending requests
- [x] Capability and assembly tests as listed in the phase notes

## Phase 3 — Unify the wake path onto the standing tool

Objective: the wake turn stops minting and registering its own
`budgetDecisionTool`; the standing tool serves wake turns too. Miss accounting
for undecided requests moves from the minted tool's `Finalize` into the
wake-turn completion path, preserving the committed bounded re-offer
semantics from `9ca8e4cd0` (3 misses → decline as `review_undecided`; failed
owned wake counts as a miss; supersession/cancellation never re-arm).

Files: `source/server/internal/taskrun/budget_review.go`
(`ClaimBudgetReview`/`budgetDecisionTool` retirement),
`source/server/internal/taskrun/extensions.go` (`missOffer` stays),
`source/server/internal/server/task_completion.go` (review claim, decision
tracking, end-of-turn miss accounting, re-arm condition unchanged).

Tests: rework the wake-path tests to the new seam without weakening them —
`TestStaleBudgetPickup` (all three subtests still see exactly
`taskrun.MaxReviewOffers` review deliveries and terminal
`review_undecided`), `budget_review_test.go`,
`task_subscription_test.go`, `budget_extension_integration_test.go`,
`budget_recovery_test.go`, `budget_review_eligibility_test.go`,
`stale_budget_pickup_test.go` `foreground_release_control` re-arm behavior.

- [x] Remove the per-turn registry registration of `budgetDecisionTool`;
      wake turns rely on the standing tool (its conditional presence is
      satisfied because requests are pending)
- [x] Keep evidence injection as wake-turn input; keep the instructions
      pointing at the (now standing) `budget_decide` tool
- [x] Move end-of-turn miss accounting for claimed-but-undecided requests
      into the wake-turn completion path: call `missOffer` per still-pending
      request of the claimed batch at turn end (below `maxReviewOffers` reset
      the offer flag; at the limit decline as `review_undecided`)
- [x] Adapt the `currentBudgetDecision` recorded-decision tracking to the
      standing tool's executions (autonomy continuation and re-arm logic
      unchanged in behavior)
- [x] Retire `budgetDecisionTool` and its `Finalize` once accounting moved
- [x] Rework the listed wake-path tests to the new seam; keep the bounded
      re-offer, failed-wake-as-miss, and no-re-arm-on-supersession assertions
      intact

## Phase 4 — Integration and fleet verification

Objective: prove the mid-turn decision end-to-end and keep all existing
guarantees green.

Files: integration tests in `source/server/internal/server/` following the
existing harness conventions (`NewPreparedDurableServer` +
scripted runner, as in `stale_budget_pickup_test.go`).

Tests: mid-turn approve resumes the paused child without waiting for turn end;
mid-turn decline terminates the child with the decline message; concurrent
mid-turn + wake decisions cannot double-grant (ledger idempotence);
`task_wait`-blocked parent scenario — the tool appears during the wait, and a
decision resumes the child before the wait times out; full focused suites.

- [x] Integration test: mid-turn decision resumes a `safe_paused` child
- [x] Integration test: ledger applies exactly one decision across a mid-turn
      decision and a later wake turn touching the same request
- [x] Integration test: conditional presence mid-conversation (tool appears
      when a child pauses while the parent turn is live)
- [x] Run the focused suites: `go test ./internal/taskrun/ -count=1`,
      `go test ./internal/server/ -run 'Budget|TaskWake|TaskCompletion|StaleBudgetPickup' -count=1`,
      then the full `internal/server` suite and `-race` on touched packages
- [x] Verify no regression in re-arm behavior:
      `TestStaleBudgetPickup/foreground_release_control` and the bounded
      re-offer count (`taskrun.MaxReviewOffers` deliveries)
