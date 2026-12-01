# Phase 6: ordinary destination resume

The initial disposable overlap test failed on the pre-change destination: resume returned before an authenticated observation of the source close. The final fixture exercises the source RPC introduced at `da96363440b9` over loopback with a fixture credential, separate SQLite connections, retained work and a blocked cleanup callback. A race run found fixture teardown could precede the asynchronous release; teardown now waits for cleanup entry and callback unlock. No production close callback changed.

For a new transfer, the destination observes the resolved source identity and original host/conversation/epoch before accepting incoming or publishing a journal. Pending polls use the remaining five-second preflight budget or earlier caller cancellation. Completion selects ordinary acquire, not a reservation; the durable row, OS lock, initialization and current/admissible owner check still govern readiness. A competitor can win. No evidence, an old peer, or a blocked observation returns to cooperation; blocked itself is not a discovery or stop reason. Unknown states refuse.

Verification (from repository root, `CERCANO_DISABLE_CREDENTIALS=1`):

```
go -C source/server test ./internal/server -run 'Resume|ObserveTerminal' -count=1 -timeout=300s
go -C source/server test -race ./internal/server -run 'Resume|ObserveTerminal' -count=1 -timeout=300s
```

Both passed (32.777s and 68.292s). Coverage includes no early readiness through cleanup, fresh and stale write capabilities, cancellation and timeout without acceptance/journal/offer, competing ordinary acquisition, unknown/blocked/old-peer policy, interrupted journal retry, and existing exact recovery receipt cleanup with unrelated acceptance retained.

Boundary: the observation is volatile, not transactional evidence relating a published handover ID and receipt to a superseding close. Existing journals stay on existing exact claim/recovery reconciliation paths. General abandonment or cleanup of such a journal would require separate durable authority; this change does not implement it. A first acquire on an already released row is unchanged. These are filtered local server tests in the shared working tree, not a full suite, deployment, live credential test, or Phase 4 verification.
