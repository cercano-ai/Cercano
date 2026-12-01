# Phase 7 acceptance: destination resume during ordinary close

`TestProductionResumeDuringTerminalDrain` complements `TestProductionResumeOwnershipAfterClose`: the destination makes its authenticated request **before** the source's admitted persistence ticket can finish. Both endpoints use the ordinary-generation server fixture against the same disposable SQLite store. A second authenticated listener on the same source lets the test observe a real `PENDING` reply to the destination's poll; the test fails on any peer RPC other than identity or close observation. Release is the pinned client's `ReleaseSession`, not a transport disconnect.

| After the destination observes pending | Required result |
| --- | --- |
| Append the last admitted turn and complete its ticket | Ordinary resume returns ready and current under a different epoch, with no receipt, operation ID or recovery confirmation. The store names the destination and new epoch. The newly attached client reads the turn and renames the conversation; the old pinned client cannot overwrite the title. |
| Append but mark its ticket uncertain (simulated lost acknowledgement) | Completion is refused. The in-flight resume returns blocked rather than offering recovery, and the durable owner and epoch remain unchanged. Only after reading back the write does the fixture reconcile the ticket and wait for completed close. |

Verified from `source/server`:

```sh
go test ./cmd/cercano -run '^TestProductionResume(DuringTerminalDrain|OwnershipAfterClose)$' -count=3
go test -race ./cmd/cercano -run '^TestProductionResume(DuringTerminalDrain|OwnershipAfterClose)$' -count=1
```

Scope: authenticated loopback client/server acceptance in one test process, with private fixture registry, synthetic external dependencies and an explicitly admitted write. Not launcher/CLI or process-death coverage, a physical storage failure, real inference, a full-suite run, or deployment qualification. No live host or user database is involved.
