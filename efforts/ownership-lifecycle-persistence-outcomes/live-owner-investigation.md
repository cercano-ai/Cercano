# Same-thread force resume: investigation, 2026-11-30

Investigation at the Phase 1 checkpoint `121770cd`. No production changes or live operations.

## Current boundary

`RecoverDeadOwner` (`source/server/internal/conversation/dead_owner.go`) takes stable ownership locks, checks the source-exclusion guard and exact durable state, and records a new epoch and receipt transactionally. The destination cannot use this path while the source still holds the conversation lock. `beginOwned` (`ownership_fence.go`) checks the capability's conversation, host and epoch against the durable owned row in the write transaction. This latter property is useful for revocation but does not create a takeover path. A close-status query would not create one either.

## Verification

From `source/server` in the effort worktree, using `/opt/homebrew/bin/go` (go1.26.3 darwin/arm64):

- `go test ./internal/conversation -run '^TestDeadOwnerRecovery$' -count=1 -timeout=60s -v`: PASS. A held lock prevents recovery even when the injected guard returns success. After lock release, a refusing guard still prevents recovery. Successful guarded recovery keeps the thread ID, changes the epoch and accepts an append.
- `go test ./internal/conversation -run '^TestOwnershipReservationWaitsForWriter$' -count=1 -timeout=60s -v`: PASS. A cooperative reservation waits on an open writer and a late source rename is refused. This is not live-owner takeover.

## Acceptance gap

With two disposable hosts sharing a writable store: stop the first host responding but leave its ownership capability alive. After a bounded ordinary wait and explicit user confirmation, require host B to persist a new turn under the original conversation ID. Resume host A and attempt writes with its original capability; assert refusal and unchanged history. Include two destinations competing for the same old epoch; an in-flight transaction; descendant and delayed callback writes; and an external action already dispatched, which must not be replayed. No such passing end-to-end result is claimed.

A compatible design must establish coverage of every relevant writer, preserve unrelated conversations, and distinguish durable revocation from stopping external actions. An old binary cannot be assumed to implement a new protocol. SQLite writer availability is a prerequisite: a read succeeding does not prove a new write transaction can commit. Do not delete lock files, fabricate ownership rows, or interpret a timeout as revocation. Production implementation requires an ownership-contract amendment, not a change to a wait duration.
