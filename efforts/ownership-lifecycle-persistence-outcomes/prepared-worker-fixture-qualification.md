# Prepared-worker fixture: focused native qualification

Tested on 2026-12-03 UTC in the separate linked worktree `/private/tmp/cercano-pws-fixture-96fe8468`, branch `fix/prepared-worker-offline-fixture-96fe8468`, on macOS 26.5.2 (25F84), Go 1.26.3 darwin/arm64. The integration candidate was left untouched.

| Run | Tested commit | Normal | Race | Runner exit | Local logs |
| --- | --- | --- | --- | ---: | --- |
| Red | `96fe846805543a320ee4048fdcdf06827c8c887e` | 8 setup denials, exit 1 | 8 setup denials, exit 1 | 1 | `/private/tmp/oq.lnq40hd1/logs/` |
| First fixed run | `f633dd885ee4134a9050341f252a55512ad980e5` | 8 pass, exit 0 | 8 pass, exit 0 | 1 | `/private/tmp/oq.qc0nhrt9/logs/` |
| Fixed repeat | `f633dd885ee4134a9050341f252a55512ad980e5` | 8 pass, exit 0 (package 0.772s) | 8 pass, exit 0 (package 4.091s) | 0 | `/private/tmp/oq.s1jupwf7/logs/` |

On red, all eight leaves in each mode failed at the caller of `preparedWorkerPolicy`, before the assertions under test. For example, normal reported `phase4_completion_wake_test.go:86: mkdir /tmp/pws-2601030: operation not permitted` and `phase4_task_claim_commit_test.go:72: mkdir /tmp/pws-3998918542: operation not permitted`. Each red mode emitted 11 fail events (eight leaves, two parents, one package), and no skips. Both fixed runs emitted a pass for each required leaf, both parents and the package, with no failures or skips.

The fix reuses the close probe's private short-root allocator. When `CERCANO_CLOSE_PROBE_WORKER_BASE` is set, it uses a unique `0700` child of the resolved, absolute private base. The length check includes the existing `res` component and uses the unchanged 38-byte worker resource root limit. Both fixtures retain their original short `/tmp` fallbacks when the override is unset. The prepared fixture still cleans up only its allocated child and preserves its layout and permissions. No production, credential, deadline, or sandbox changes.

## Commands and evidence

All three runs used a committed `git archive`. SHA-256: red `2692b8c8f4dff59d669fae67d30a73cdcb66d8ac4893ed1e197331b6e8f2d556`; fixed (both runs) `75b9ee9a496632b1dfa1b83a6ec4bac9b6e0bfc6c07c5da8f67b4927d3512764`.

From the linked worktree, invoked `/usr/bin/python3 focused.py --go /opt/homebrew/bin/go`. The exact focused driver and launch consoles/exits are preserved under `/private/tmp/oq.lnq40hd1/logs/focused-launch/`. Driver SHA-256: `f4c1fca30fb8d8b35ae6e9db4993b6a2e1a1d8e213c2e8ddcb4f7d687910a7d6`. It changes only the required branch and scheduled gates of `qualify-macos.py` (SHA-256 `54b9f4e8b04ae898b9c390c0afcf05f0b2757c9f5143f216b9218b3b64b1649c`); it retains the profile, environment, preflight, JSON validation, and teardown diagnostics. From the server module in the archive, under the generated sandbox:

```sh
re='^(TestPhase4CompletionWakeSQLite|TestPhase4TaskAndClaimCommitReplies)$/^(committed|pre-canceled|commit-failed|lost-response|lost-start-and-terminal|lost-terminal|lost-initial-claim|acknowledged)$'
go test -json ./internal/server -run "$re" -count=1 -timeout=120s
go test -race -json ./internal/server -run "$re" -count=1 -timeout=120s
```

See `results.tsv`, `phase4-pws{,-race}.command` for the exact isolated invocations, `.sb` for each profile, and `.jsonl` for leaf results. All three preflights passed the file, socket, and signal controls. All six worker-base checks and test stderr files were empty. The first fixed run's postcheck matched only the evidence-polling shell (PID 63019), because its command line contained the qualification root; the raw record is retained. The red and fixed repeat postchecks were empty. The repeat used the same driver without putting the qualification root in the polling command line.

## Limits

This covers only the eight selected leaves, one execution per mode per invocation, not the full server/CLI suites or installed-host behavior. The runner used disposable SQLite and fixture-only endpoints, fresh private HOME/XDG/temp paths, disabled credentials, and offline Go settings with the existing module cache. No live hosts, databases, or credentials were used. The sandbox allows fixture loopback and denies outbound to fixed and observed listener/bound-UDP ports; snapshots can differ by phase, and a later listener on an unlisted port is not covered. Empty worker-base and process-signature checks are not exhaustive teardown proofs. See [native qualification](native-qualification.md) for the sandbox's limits.
