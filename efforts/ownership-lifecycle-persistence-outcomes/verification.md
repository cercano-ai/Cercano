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
