# Disposable Force Resume test

`source/server/internal/conversation/force_resume_prototype_test.go` runs two independent processes from the Go test binary, A and B, on one local machine. Each scenario creates a fresh private WAL SQLite database in `t.TempDir`. A initializes one thread, persists a structured tool intent through the production append path, records one external dispatch in a test-owned file, and parks on a pipe. A keeps its original capability locally usable. B reads the durable offer and attempts the confirmed cutover. After B appends a new user turn to the same thread, the harness wakes A to attempt a late append. The harness bounds IPC and process cleanup and reaps both children before removing the fixture.

- The cutover's test-only transaction checks the fixture contract and compare-and-swaps the exact thread/owned state/owner/epoch (and reservation fields). It returns B's fresh capability only after commit. No consent, incorrect owner, incorrect epoch, and a delayed competing C offer with A's former epoch are refused. The coordinator submits C's delayed offer on a separate connection; this is not a simultaneous three-process race.
- In the held-writer case, A obtains a production `beginOwned` transaction and makes an uncommitted title change. B can read the offer but is refused at SQLite writer admission (`SQLITE_BUSY`, configured busy timeout 80 ms, harness deadline 2 s). The harness checks that no B epoch/capability is returned and A's durable ownership and transcript remain unchanged. A commits; B retries the same offer and succeeds. A's committed title survives the cutover.
- B reads the original structured tool intent but appends only the explicit new input. After the wake, A's actual `Append` fails at the stale-epoch fence. The observer checks exact ordered turns before and after the late attempt and verifies the independent append-only dispatch file still contains exactly one record.

## Boundary and limits

The fixture uses a separate declaration, `cercano-test-only-revocable-force-resume` / schema version `101`. It reuses production transcript and ownership DDL with the append column present at creation and a minimal task-table stub for connection-local fence triggers. No migrations run. The test verifies public opening rejects the test declaration and production declarations do not match the fixture. The private test adapter requires the fixture marker and constructs a store only for this contract. The cutover uses production `beginWrite` (immediate writer admission) and `checkOwnershipContract`; A's initial and late appends and B's continuation use the unmodified production `Append` / `beginOwned` path, including its transactional row fence. Bootstrap, cutover, and issuing capabilities without stable locks are test-only and do not alter or bypass locks on an existing contract.

This demonstrates a local persistence boundary, not a shipped Force Resume feature, a live-owner recovery API, or remote/network-filesystem support. The sentinel checks this harness's explicit-new-input path; it does not exercise production recovery/replay logic, reconcile tasks, guarantee exactly-once dispatch, or prevent external actions by a previously running process. The prototype does not provide production consent UX, crash/commit-uncertainty recovery, or mixed-version compatibility.

## Repeat from the worktree

```sh
cd source/server
/opt/homebrew/bin/go test ./internal/conversation -run '^TestForceResumePrototype$' -count=1 -v -timeout=45s
/opt/homebrew/bin/go test ./internal/conversation -run '^TestForceResumePrototype$' -count=30 -timeout=60s
/opt/homebrew/bin/go test ./internal/conversation -run '^(TestDeadOwnerRecovery|TestOwnershipReservationWaitsForWriter|TestOwnershipLockProcessExit)$' -count=10 -timeout=60s
```

Passed on Darwin arm64 with Go 1.26.3: the verbose run showed distinct A/B PIDs in each scenario and writer-admission refusal in about 85 ms; both scenarios passed 30 repeats (package time 6.942 s), and the nearby ownership tests passed 10 repeats (package time 1.019 s).
