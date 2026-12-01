# Ordinary close and reopen: coverage ledger

Interim evidence, not final candidate sign-off. A test on one revision does not qualify later changes. All cited acceptance uses disposable state.

| Boundary | Evidence | What this does not establish |
|---|---|---|
| SQLite transactions | [Phase 3 storage report](phase3-storage.md): normal package runs and focused race ×10. Multi-statement abort, explicit rollback, acknowledged commit, and commit followed by an injected lost response have distinct results. | A visible row is not a production acknowledgement; losing the fixture response does not simulate a crash. |
| User input | `95a9d1753fbe`, [input checks](phase4-foreground-input-ack.md): cancellation before append allowed release; lost acknowledgement retained one stored input and excluded the successor. | Originally red for a missing diagnostic category. With [the repair](phase4-input-first-reporter.md) at `d0ec91f6f`, the SQLite input test and first-reporter control passed an independent `-race -count=1` rerun. The category identifies the input write, not its commit outcome. |
| Assistant output and transport | `85dfd2595b6c`, [disconnect test](phase4-delivery-loss.md): three normal and ten race runs. Actual client disconnect after a confirmed append allowed fresh ownership; the same disconnect with a lost storage acknowledgement did not. | Synthetic runner; not installed CLI or a real provider. |
| Task completion | `032c2b38aa7a`, [claim and finish tests](phase4-task-claim-commit-verification.md): normal and race ×5. Lost terminal-commit and initial claim replies retained exact ownership without replay; an acknowledged control resumed. [Wake verification](phase4-completion-wake-verification.md) separately checks pending/claimed handling at the human boundary. | Not a driver crash or proof about any historical stuck task. |
| Summary checkpoint | [Phase 5](phase5-compaction.md): `TestVerifiedCheckpointTerminalResume` checks one identified SQLite save and independent chat-write uncertainty. | Cancellation is not a join. A provider that ignores cancellation can retain authority; reopening before its return and late-result isolation are not established. |
| Source status and destination wait | [Source](source-close-observation.md), [destination](phase6-destination-resume.md): exact-epoch observation, bounded wait, cancellation, competition and old-peer cases. [Production drain](phase7-acceptance.md): loopback with pinned client, restored final turn, fresh usable binding, stale-client refusal and uncertainty control. | Hosts in the production-drain test run in one test process; a fixture admits the held write. |
| Worker process and callbacks | [Prepared worker](phase5-prepared-worker.md): production callback installation with a disposable worker process; tests separate owned process exit from callback completion. | Not by itself a client-to-worker close/reopen journey. The worker ledger read-versus-mutation review finding needs its own fix and verification. |
| CLI, installation and platform | Earlier client model, native recovery and process-exit tests cover specific flows (see [baseline](lifecycle-baseline.md)). | Native recovery is not ordinary reopen. No claim here about an installed terminal, live provider, other operating systems, or crash during commit/unlock. |

## Old hosts

A peer may not implement `ObserveTerminalClose`. Lack of evidence, an RPC timeout, or an unavailable process does not prove release or authorize stopping it. Once the destination has observed a pending close, loss of evidence refuses that wait; this is not a persistent promise across requests. A completed observation permits only an ordinary acquisition attempt: a competitor can win. Existing handover journals still require exact receipt reconciliation. Installing a newer destination does not clear outstanding tickets on an older source or reconstruct evidence that source never recorded; separately authorized recovery may still be necessary.

## Final gate

Add the exact revision and result of the combined authenticated client/worker journey and final normal, race and build gates after execution. Earlier results, including the nine failing server packages in the archived baseline, are not a substitute for these gates.
