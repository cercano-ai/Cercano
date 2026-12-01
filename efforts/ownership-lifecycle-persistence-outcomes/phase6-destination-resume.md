# Phase 6: ordinary destination resume

The initial disposable overlap test failed on the pre-change destination: resume returned before an authenticated observation of the source close. The final fixture exercises the source RPC introduced at `da96363440b9` over loopback with a fixture credential, separate SQLite connections, retained work and a blocked cleanup callback. A race run found fixture teardown could precede the asynchronous release; teardown now waits for cleanup entry and callback unlock. No production close callback changed.

For a new transfer, the destination observes the resolved source identity and original host/conversation/epoch before accepting incoming or publishing a journal. Pending polls use the remaining five-second preflight budget or earlier caller cancellation. Completion selects ordinary acquire, not a reservation; the durable row, OS lock, initialization and current/admissible owner check still govern readiness. A competitor can win. On the first observation, no evidence, an old peer, or a blocked observation returns to cooperation; blocked itself is not a discovery or stop reason. Unknown states refuse.

Verification (from repository root, `CERCANO_DISABLE_CREDENTIALS=1`):

```
go -C source/server test ./internal/server -run 'Resume|ObserveTerminal' -count=1 -timeout=300s
go -C source/server test -race ./internal/server -run 'Resume|ObserveTerminal' -count=1 -timeout=300s
```

Both passed (32.777s and 68.292s). Coverage includes no early readiness through cleanup, fresh and stale write capabilities, cancellation and timeout without acceptance/journal/offer, competing ordinary acquisition, unknown/blocked/old-peer policy, interrupted journal retry, and existing exact recovery receipt cleanup with unrelated acceptance retained.

Boundary: the observation is volatile, not transactional evidence relating a published handover ID and receipt to a superseding close. Existing journals stay on existing exact claim/recovery reconciliation paths. General abandonment or cleanup of such a journal would require separate durable authority; this change does not implement it. A first acquire on an already released row is unchanged. These are filtered local server tests in the shared working tree, not a full suite, deployment, live credential test, or Phase 4 verification.

## Evidence loss during one wait

On feature tip `8fa9492ae`, a disposable second-poll `NO_EVIDENCE` or `Unimplemented` after an authenticated `PENDING` caused a force RPC attempt and left a resume journal. A deadline already refused safely. Separately, the 65th concurrent terminal drain made the oldest live drain report `NO_EVIDENCE`. The destination now refuses loss of evidence or a newly blocked result within that wait, before publishing or selecting force/recovery. Cancellation only ends the waiter. This is not a durable latch across requests or process restarts. An evicted close can become unrecognizable once settled; missing evidence never proves release. First-observation compatibility and stop eligibility have not changed.

Regression fixtures assert no source mutation RPC, journal publication, acceptance, or recovery offer, with independent conversation progress during a suspended poll. The source fixture checks 65 concurrent drains through cleanup, then only the 64 recent results. Verification uses the filtered normal and race commands above; no live hosts, deployment, full suite or schema migration.
