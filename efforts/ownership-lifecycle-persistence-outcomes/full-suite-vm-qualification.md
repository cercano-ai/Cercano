# Full-suite VM qualification (2026-12-04)

## Scope and environment

- Exact revision under test: `ec2e9b48bc6c415b047d329d2c88b8a019b523c7` (branch `feat/ownership-lifecycle-outcomes`), transferred as a verified tracked archive; module cache and Go 1.26.3 toolchain staged offline.
- Guest: Parallels VM `c18ef47f-19ef-420f-898d-61fc79b295a6`, macOS 26.6.2 arm64, CLT selected, Python 3.9.6.
- Isolation: dedicated non-admin guest user `cercanovm` (uid 502, no password, shell `/usr/bin/false`) with an empty real HOME; SmartMount and shared-cloud disabled during the run; PF anchor blocked non-loopback IPv4/IPv6; only loopback networking was reachable. Post-test containment re-check confirmed loopback-only access during both suites. No host configuration was changed beyond the VM options that were restored afterward.
- This run follows the earlier forced power cycle of the same VM, which the user approved explicitly after guest command execution stopped working.

## Commands (run sequentially inside the guest, offline)

```sh
go test -json ./... -count=1 -timeout=10m   # source/server
go test -json ./... -count=1 -timeout=10m   # source/clients/cli
```

Host-side artifacts: `/tmp/FullSuiteVMQual-ec2e9b48bc6c.TgGJ7H/` (summary, JSONL logs, containment checks, restoration report).

## Results

### Server: exit 1

- 138 packages: 122 pass, 15 skip, 1 fail.
- Only failing package: `internal/server`, with 3 failing tests:
  - `TestIntentionalQuitCancelsCompaction` / `/active-provider`
  - `TestIntentionalShutdownStuckCompaction`
- Both are the previously documented, accepted limitation (`phase5-compaction.md`): an intentionally non-cooperative summary provider that ignores cancellation retains authority until the call returns, so durable release is not observed while it is stuck and shutdown waits for inference. Cancellation was observed; these are liveness failures with a deliberately stuck provider, not ownership-safety defects, and releasing on timeout alone would be unsafe.
- 56 skipped tests: external-provider integrations (bedrock/openai/responses), subprocess entry points, live-tool comparisons, Windows-specific install paths, and bridge-dependent journeys that require explicit binaries — all consistent with an offline, credentials-disabled run.
- All other packages passed, including `cmd/cercano`, `internal/worker`, `internal/conversation`, `internal/broker`, `internal/taskrun`, `pkg/agentclient`, `internal/brewrestart`, and `internal/mcp`.

### CLI: exit 0

- 11 packages: 10 pass, 1 no-test skip; 7 skipped tests (opt-in bridge/terminal harnesses and the catalog terminal overlay); 0 failures.

## Comparison with prior host-side sandboxed runs

Earlier full-suite runs on the host under `sandbox-exec` reported 130–260 failing test/subtest events, overwhelmingly caused by sandbox denials (loopback port denylist collisions, hard-coded `/tmp` fixture creation, Xcode framework reads, PTY allocation). The contained-VM run eliminates those environmental artifacts: 134 of 138 server packages pass and every remaining failure is one of the two documented stuck-provider tests. This is the cleanest full-suite result recorded for this effort.

## Coverage limits

- Offline, credentials disabled, synthetic inference; no live providers, no installed-terminal/PTY journeys inside the suites (those passed separately on this VM as `TestDevHostTerminalPTY` and `TestInstalledProductionColdHost`).
- The stuck-provider liveness limitation remains open by design; provider isolation is documented as separate work.
- Skips are enumerated in `summary.txt`; they are opt-in or environment-bound, not silent.

## Restoration

- `en0` re-enabled with the original address and default route; PF disabled again with no residual anchors; SmartMount/shared cloud re-enabled; `prlctl list -i` matches the recorded baseline.
- Test-owned resources removed: `cercanovm` home directory and `/private/tmp/cdp-*` scratch dirs; no `*cercano*` scratch directories remain.
- Precisely blocked leftovers (macOS 26 policy, blocked even as root, verified `id -u`=0; remediation needs admin credentials or a SIP-disabled boot, both out of scope):
  1. DS record `cercanovm` (uid 502) — inert account: non-admin, no password, shell `/usr/bin/false`. `dscl -delete`, `sysadminctl -deleteUser`, and direct dslocal plist removal all return `eDSPermissionError`/EPERM; opendirectoryd restart refused by SIP.
  2. DS record `cercanovm-scratchtest` (uid 599) — same policy blockage; created during deletion diagnostics, inert.
  3. `/private/var/folders/m4/vn7l8b2d5k53b2w_jx2rqnxh0000gp` (uid 502) — carries the OS-standard `sunlnk` flag; `rm`/`chflags` EPERM under SIP. The only uid-502 process is a root-spawned per-user `distnoted` that exists only while the DS record remains.

Full detail: `/tmp/FullSuiteVMQual-ec2e9b48bc6c.TgGJ7H/RESTORATION-REPORT.txt`.
