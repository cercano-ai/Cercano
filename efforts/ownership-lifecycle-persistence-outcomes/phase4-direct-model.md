# Phase 4 supplement: direct SessionModel and absent CLEAR

## Direct RPC compatibility (tests only)

`TestPhase4DirectSessionModelCompatibility` uses in-memory gRPC transport, a temporary prepared SQLite database and the development-host authentication interceptor. The fixture retains an owner and attaches a terminal using exact host/conversation/epoch/attachment pins. Pins alone are rejected at authentication. With authentication and those same pins, direct status returns the saved override, but direct CLEAR, SET and TIER still reach the existing refusal for missing explicit ownership capability. A separate SQLite connection verifies the route, ownership record and conversation metadata are unchanged after each refusal. The legacy fixture still accepts direct SET, status and repeated CLEAR. These tests do not launch a development host or exercise model inference.

Direct `SessionModel` still does not grant ownership or enter retained work. In particular, the SET/TIER `EnsureConversation` prerequisite is not newly admitted or accounted. There are no RPC, auth, or attachment changes.

## Separate storage-boundary change: authorized absent CLEAR

`TestPhase4ScopedAbsentRouteClearReleases` reproduced the false blocker with the original `chat_route.go` from `be71d95af`: the admitted foreground scope ran CLEAR after terminal close, but the absent override caused the call to return `session model route write is not confirmed`. Its sealed ticket had `UnknownWrites:1` and remained unresolved. The old owner stayed durable and ordinary resume on the destination was blocked. This used disposable SQLite and the normal lifecycle RPCs, not forced recovery.

The coexistence CLEAR path now verifies exact-target authorization through `beginOwned`, checks absence in that same write transaction, and still executes the fenced DELETE. Only verified absence plus a reported zero-row DELETE and a positively acknowledged commit produce `OutcomeNoOp`. A positive deletion still produces `OutcomeCommitted`; a commit error leaves the result unknown even when SQLite actually committed. The legacy path, generic zero-row policy, and ownership helpers are unchanged.

With this change the same scoped regression sees a settled ticket without unknown or pending writes, waits for source teardown, observes the release, and resumes with a fresh epoch without creating an override. `TestPhase4AbsentChatRouteClearEvidence` checks missing, wrong-target, foreign-store and stale-epoch capability refusal while the override is absent, `OutcomeUnknown` on a real commit followed by a simulated lost acknowledgement, and a zero-row DELETE of a still-present override (also unknown). The storage acknowledgement seam is per call and test-only; it is not a transport-loss probe.

Validation: `go test ./internal/conversation` and the focused server tests passed. The baseline reproduction used a Go overlay with the original route storage file and excluded concurrent task-completion edits; the final focused tests also ran without the overlay.
