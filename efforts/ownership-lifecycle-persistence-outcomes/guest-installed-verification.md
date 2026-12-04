# Isolated macOS guest verification — `ec2e9b48bc6c`

Exact test source: `ec2e9b48bc6c415b047d329d2c88b8a019b523c7`.
Test-owned Parallels guest: `c18ef47f-19ef-420f-898d-61fc79b295a6`.
This note records focused evidence only; it does not change plan status.

## Verified `TestDevHostTerminalPTY` run

Host artifacts: `/tmp/TestDevHostTerminalPTY-ec2e9b48bc6c.actual.44qKrF/`.
From staged `source/server`, the actual command was
`go test ./cmd/cercano -run '^TestDevHostTerminalPTY$' -count=1 -v -timeout=210s -buildvcs=false`.
**PASS**: test 15.76s, package 16.208s; Go test, guest command, and transaction
all exited 0. The transcript reports active X disconnect, B start, exact busy-X
transfer refusal, Y transfer while X ran, durable X completion/notification,
A release/retirement, and B still usable (`test.log`).

`stage.log` verifies the 209966791-byte bundle SHA-256
`84920bec4f26cb72a183c1f1b8de693d61149d2d9977ce3a2039b23e42c5eb39`;
`test.log` verifies its revision and 16,459-entry manifest. The run used UID
501, private HOME/temp/caches, offline Go 1.26.3 (`darwin/arm64`), installed
Command Line Tools SDK, sandboxed loopback/private Unix sockets, and a real
`/dev/ttys000` PTY. The sandbox denied `/Volumes` and `/Users/Shared` listings.
Guest PF blocked in/out on non-`lo0`; guest Ethernet was down. Isolation
probes rejected non-loopback routes and exchanged loopback traffic on IPv4
and IPv6. Post-test evidence still showed the PF barrier in place.
`pf-restore.log` and post-reboot checks verified original PF rules/disabled
state, original VM configuration/running state, active `en0`, and restored
IPv4 default route. No host settings changed (`restoration.txt`).

The staging log includes an unsuccessful first attempt (exit 1) before the
successful retry. The test's exit trap logged permission errors removing the
read-only module-cache copy; the test and transaction still exited 0. The
later guest scratch check found neither that private root nor the staged
bundle directory. This was one normal-mode test with synthetic dev-host
fixtures, not a live-service run, race run, full suite, or shipping-entrypoint
cold-host test.

## `TestInstalledProductionColdHost` — blocked at prerequisite; test not run

Host artifacts: `/tmp/TestInstalledProductionColdHost-ec2e9b48bc6c.actual.4jzZI5/`.
Rechecked the same archive's SHA-256 (above), full revision and manifest SHA-256
`a0a20dac67a6602ae826c3a78360d4d8bb05d1e40d08a85805a02636e63255a9`.
The archived `installed_cold_host_test.go` matched the exact revision's file
(SHA-256 `6de1e24a0ac718813083c5186a1a64abd4da3a5c6829c5d4cfae8a6fa7ec3d3f`).
The test builds the shipping entrypoint without dev tags and starts two
private installed keg copies. Its readiness and detached-host cleanup call
absolute `/bin/ps -axo pid=,command=`. The test filters the returned inventory
by exact fixture keg paths plus `development-host` **after** enumeration;
that is not a restriction on what `ps` can enumerate.

Reused the successful PTY task's `pf-on.sh`, `pf-off.sh`, and `isolation.py`
unchanged, its transaction driver for the preflight and restoration, and its
suitable sandbox rules with same-sandbox-only signaling added. The PTY test
script itself targets a different fixture. On macOS 26.6.2 (25G83), the final
preflight used UID 501, private empty HOME/temp and a scrubbed offline
environment. Host shared folders and shared profile were off, the probe saw
no shared mounts, guest PF blocked non-loopback traffic, and `en0` was down.
The original isolation probes rejected non-loopback routes and verified IPv4
and IPv6 TCP loopback; the barriers were still in place after the preflight.

The sandbox refused the guest's setuid `/bin/ps` with **`Operation not
permitted` (exit 126)** (`isolated-preflight.log`, `preflight.exit`). Preliminary
probes also saw the denial with a permissive sandbox; exploratory probes had
a shell quoting error and a sandbox profile trap (exit 133). Outside the
sandbox the process inventory was not fixture-only, so that was not a valid
fallback. No product test, build, or detached fixture was started, the
bundle was not restaged on the guest, and there is no cold-host test exit
or pass/fail result. No live services or shared host paths were used.

The live PF teardown released its token, flushed the rules and brought
Ethernet up, but the empty `com.apple/000-cercano-pty` anchor remained listed;
the baseline comparison failed and the transaction exited 1. Stop/start
restoration verified the VM's original configuration and running state.
Post-reboot logs verified disabled PF, original rules/NAT and anchors with
no test anchor, an empty state table, active `en0`, and the original IPv4
default route. A follow-up check had a `prlctl` invalid-argument error and
its retry lost the temporary comparison directory; the final read-only
check exited 0 and confirmed both the restored state and absent PF scratch
(`pf-restore.log`, `restored.log`, `restored-network.log`, `final-state.log`).
No host settings changed.
