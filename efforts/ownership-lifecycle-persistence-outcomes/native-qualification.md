# Native macOS qualification

From the existing linked `feat/ownership-lifecycle-outcomes` worktree, with tracked changes clean:

```sh
/usr/bin/python3 efforts/ownership-lifecycle-persistence-outcomes/qualify-macos.py
/usr/bin/python3 efforts/ownership-lifecycle-persistence-outcomes/qualify-macos.py --full
```

The first command builds the production server and CLI, builds normal and race server test bridges from the same committed archive, and runs the explicit close checks. `--full` adds `go test -json ./... -count=1 -timeout=10m` in the server module and **then** in the CLI module, even if earlier checks or the server suite failed. It needs non-root macOS with working `sandbox-exec`, system Ruby and Python 3, Xcode/clang/SDK, native Go (the modules require Go 1.26 or newer), and an already populated Go module cache. Use `--go /absolute/path/to/go` and `--modcache /absolute/path/to/pkg/mod` if needed. Missing dependencies fail offline; the runner does not populate the cache or fetch a toolchain. On this Mac use `--go /opt/homebrew/bin/go` if Homebrew is not on `PATH`.

## What runs and what counts

- The runner requires the feature branch and a linked worktree, rejects tracked changes, and tests a `git archive` of committed `HEAD`. Untracked files in the worktree are not used. The logs identify the exact revision and archive hash.
- `TestOrdinaryCloseJourney` and `TestReopenTerminalCloseDeadline` run separately, with normal CLI tests using the normal server bridge and race CLI tests using the race bridge. Ordinary-close uses synthetic inference and a real worker socket. Pending-close exercises the destination deadline after a scripted authenticated `PENDING` observation; it does not claim the bridge produces that source state in the same journey. The separate server pending tests exercise overlap, observation policy/selection/retention and timeout behavior in normal and race modes.
- Explicit checks must emit passing JSON events for the requested tests, with no skips. A failed bridge build marks its dependent checks blocked, not passed. The standard full CLI suite does **not** receive `CERCANO_RESUME_PROBE_BINARY`; bridge-dependent skips are separately listed, not replacements for the explicit tests. Other full-suite skips are likewise reported. An unsuccessful command, missing explicit test, incomplete results, or detected teardown residue makes the aggregate run nonzero. `results.tsv` separates raw command exits from runner judgments.

## Isolation and limits

Each invocation leaves a private `/private/tmp/oq.*` root. Every step has its own HOME, XDG paths, and temp tree for fixture stores and sockets, including a short worker base for Darwin's socket-path limit. Tests run with a fresh environment, `CERCANO_DISABLE_CREDENTIALS=1`, no credential service lookup, no external network, no writes outside disposable paths (other than the permitted null/tty device), and a file-content allowlist for tools, the read-only module cache/source, and scratch. Filesystem metadata is not hidden. The sandbox self-check exercises positive and negative file/socket/signal controls against **runner-owned sentinels**, not installed services. If it fails, no build or test starts.

Protected `PATH` is the installed Go `bin`, a private runner-owned alias directory, and the fixed system paths; it never inherits the caller's `PATH`. The aliases `git`, `cc`, `clang`, and `python3` point to real executables under the selected Xcode developer directory, already readable by the sandbox. The runner requires those executables and records their resolved targets in `logs/tool-paths.tsv`. The alias directory is not sandbox-writable. This avoids the `/usr/bin` developer-tool launchers for those names without adding profile permissions. It does not redirect absolute paths such as `/usr/bin/xcrun`. Compiler invocations still need the runner's `SDKROOT` or an explicit SDK selection.

The `b783f3a8` triage counted 87 Xcode framework-denial leaves per revision: 41 builtins, 37 gitflow, four web, four `cmd/cercano`, and one brewrestart. The reduced launcher failure was exit 71: `xcodebuild` could not open `DVTSystemPrerequisites.framework` in Xcode's `Contents/SharedFrameworks`, outside the allowed developer directory. On the archived `b783f3a8` source, the actual runner preflight and local tool probes passed with the aliases, as did 17 selected gitflow, builtins, web, and brewrestart tests. This is not a full-suite pass. Three selected dev-host tests still failed because their nested cgo build drops `SDKROOT` and Clang cannot find SDK headers; the selected Python launcher PTY test reached real Python but could not allocate a PTY. Neither boundary was widened.

Builds have no network access. Tests can bind loopback and use fixture Unix sockets under the step root. The runner denies outbound connections to common service ports and all TCP listener and bound UDP ports observed before each step (the deny set accumulates). The runner exports that phase's exact deny set as comma-separated `CERCANO_TEST_DENIED_LOOPBACK_PORTS`; the shared cutover gRPC fixture uses it to discard conflicting TCP listeners before publishing endpoints, without changing sandbox rules. When the variable is unset, the fixture uses its first bind as usual. This is **not** a network namespace: a new service binding a different loopback port after the snapshot is not covered by that denylist. Do not start/restart live services concurrently. The sandbox and controls are for running the committed tests, not for safely executing hostile code. The runner does not contact, restart, stop, or repair installed Cercano hosts, or use a VM.

Signals from test code are limited to same-sandbox processes. On a timeout or interrupt the runner signals only the process group it started; tests that create their own groups must reap them. Worker-base checks and the signature-based process listing are diagnostics, not proof that every possible detached process was reaped. No name-based process kill or live-state cleanup is performed. Review the evidence before removing the disposable root; it may contain synthetic fixture data as well as build artifacts.

The evidence directory printed on startup contains exact sandbox profiles/environments/commands, port snapshots, exit files, stdout/stderr, JSON events, fail/skip lists, and process postcheck. `sandbox-exec` is macOS-specific and deprecated; a passing run would not certify installed-terminal, live-provider, cross-platform, or crash-recovery behavior.

## Local evidence

Historical logs: `/private/tmp/lc.2hm0US/logs/` records both full suites and both ordinary journeys failing, with builds passing at `20109254682a`. `/private/tmp/jc.CEv2nk/logs/` records both focused ordinary journeys and matching bridge builds passing on an archive of that base with three fixture files patched, as described in [ordinary-close bridge isolation](ordinary-close-bridge-isolation.md). Neither is evidence for the current candidate. The earlier runner did not explicitly qualify the pending-close CLI journey.

During runner bring-up, `/private/tmp/oq.ku3jcqvs/logs/` failed closed at sandbox launch and `/private/tmp/oq.8cakdbo3/logs/` failed closed at Ruby initialization. The self-check now permits a literal root-directory read (not its contents recursively) and disables RubyGems. `/private/tmp/oq.h1gkxjy3/logs/` passed sandbox preflight and builds, then ordinary-close failed before close: the bridge reported insufficient path budget under the named stage directory. That run was stopped and the runner switched to short numbered stage directories; it is not qualification evidence.

### Completed local `--full` run

On 2026-12-03 UTC, the short-directory runner tested `d18a3d027d2b3a75597b44efa152bbed81ff08aa` on `feat/ownership-lifecycle-outcomes` (macOS 26.5.2 build 25F84, Go 1.26.3 darwin/arm64). The tested archive SHA-256 is `e1c8fde1d6497d6b36df7c9f1b9dbb0b76cfe1df13356aaa8c03296b697a9c3a`. Runner source SHA-256 is `54b9f4e8b04ae898b9c390c0afcf05f0b2757c9f5143f216b9218b3b64b1649c`. The product source tested predates the runner/docs-only checkpoint.

| Gate | Exit | Observed result |
| --- | ---: | --- |
| Sandbox preflight | 0 | File, socket, and signal controls passed |
| Production server and CLI builds | 0 each | Both passed |
| Server test bridge builds | 0 each | Normal and race passed |
| Explicit ordinary-close CLI | 0 each | Normal and race passed, no skips |
| Explicit pending-close CLI | 0 each | Normal and race passed, no skips |
| Eight explicit server pending-close tests | 0 each | Normal and race passed, no skips |
| Full server suite, first | 1 | 15 package and 256 test/subtest fail events; 72 skip events |
| Full CLI suite, second | 1 | 1 package and 2 test/subtest fail events; 7 skip events |
| Aggregate runner | 1 | Qualification is not green |

`server-full` ran 01:15:34–01:17:47 UTC and `cli-full` ran 01:17:47–01:17:57 UTC. The process postcheck and all worker-base checks were empty. Raw logs: `/private/tmp/oq.d4y3f7af/logs/` (start with `results.tsv`, then `server-full.jsonl`, `cli-full.jsonl` and the corresponding `*.fail.tsv`, `*.skip.tsv`). Launch console and aggregate exit: `/private/tmp/oq-launch.tMeumK/{console,exit}`.

Bounded triage: the server log shows hard-coded `/tmp/dh-*` and `/tmp/cdp-*` directory creation denied outside the phase root. `TestIntegration_FullTurnWithToolCall` also hit `EPERM` when a fixture bound port 58282, which was in that phase's accumulated denylist. In the CLI, `TestCtrlCProgramShutdown/idle/unconfirmed-interruption` timed out at `ctrl_c_shutdown_test.go:128` and failed its parent; the cause is not established. The ordinary and pending CLI full-suite skips are intentional without the bridge, and both tests passed separately above. Comparing test/subtest failure IDs to the earlier `20109254682a` logs yielded 26 overlapping server IDs and no overlapping CLI IDs. Different revisions and isolation profiles mean this comparison cannot classify the unexplained failures as baseline or regression. No fixture assertions, timeout budgets, or isolation protections were relaxed to obtain a pass.

### Focused close-journey rerun (2026-12-03)

Tested the archive of `a442385fe51084c237e7024a9a44e491408c6899` on macOS
26.5.2 with Go 1.26.3. The reduced driver omitted unrelated builds and tests;
the private sandbox profiles, preflight, clean environments, deny snapshots,
and JSON and cleanup checks were unchanged. Preflight's file, socket and signal
controls passed. From `source/server`, `go test -c -o <bin>/bridge ./cmd/cercano`
and `go test -race -c -o <bin>/bridge-race ./cmd/cercano` both exited 0. From
`source/clients/cli`, each row ran `go test [-race] -json ./internal/ui -run
'^(${test})$' -count=1 -timeout=120s` separately with
`CERCANO_RESUME_PROBE_BINARY` set to the matching bridge.

| Test | Mode | Bridge | Exit | JSON failures / skips | Test / package seconds |
| --- | --- | --- | ---: | --- | --- |
| `TestOrdinaryCloseJourney` | normal | `bridge` | 0 | 0 / 0 | 5.56 / 6.056 |
| `TestReopenTerminalCloseDeadline` | normal | `bridge` | 0 | 0 / 0 | 5.24 / 5.628 |
| `TestOrdinaryCloseJourney` | race | `bridge-race` | 0 | 0 / 0 | 7.34 / 9.007 |
| `TestReopenTerminalCloseDeadline` | race | `bridge-race` | 0 | 0 / 0 | 6.70 / 8.209 |

Both pending runs passed all five subtests. Worker-base and process postchecks
were empty. Logs, exact commands and profiles, and the reduced driver are in
`/private/tmp/oq.ux924o26/logs/`; see `results.tsv` for UTC timestamps.

The ordinary journey consumes the source manifest and the destination selection
published by `TestOrdinaryCloseJourneyBridge`. Both endpoints come from the
same `startOrdinaryGenerationFixtureWithPolicy` TCP listener slot; the worker
uses a Unix socket. The bridge now supplies a bounded denied-port-aware listener
only for those two hosts, and the pending journey applies the same allocation
pattern separately to its scripted peer. The historical `56756` denial could
not be matched to the source or destination instance from the available failure
output, and the rerun did not reproduce that allocation. The passes are not a
deterministic exercise of the rejected-bind branch. The deny set remains a
snapshot, not a network namespace. The pending case still scripts the source
observation rather than testing source generation of `PENDING`. No live host
or full suite was run.
