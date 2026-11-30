# Maintained private-host fixture acceptance (not activation)

The runnable harness promotes the independently reviewed corrected scratch fixture
(`scratch/google-package-private-host-corrected-review.md`). This is bounded
trusted-parent capability selection, not inherited-capability revocation or
hostile-parent isolation. Historical `scratch/google-package-private-host.md`
and `scratch/google-package-private-host-q5br2e8q/controls.json` remain authoritative
for the **old** failing predicate: exit 29, OTHER INHERITED LISTENER ACCEPT ALLOWED,
with and without its Unix exception. Historical harness bytes are retained in the
promotion evidence's `historical-harness/`, with SHA-256 inventory. Never recast
that failure as a passed revocation experiment.

## Invocation and exact dependencies

On this reviewed Darwin host (Homebrew Python 3.14 and Go), from any cwd:

```text
/opt/homebrew/opt/python@3.14/bin/python3.14 -I -B /absolute/checkout/verification/google-workspace-package/test_private_host_audit.py
/opt/homebrew/opt/python@3.14/bin/python3.14 -I -B /absolute/checkout/verification/google-workspace-package/private_host.py /absolute/evidence.json /absolute/new-scratch-output
```

Supply explicit existing `real_bundle.py` evidence: `relocated`, externally
retained `manifest_sha256`, and `work` (the original assembled directory must be
absent). Do not generate a new anchor from unreviewed installed bytes. The runner
verifies before tests and after each installed mode. No assembly, download, shared
prepared runtime, static entry/launch/policy edit, or production edit is needed.

Local imports: `private_host.py` -> `bundle.py`; preflight
`private_socket_controls.py` -> `real_bundle.py`, `controls.py` ->
`descriptor_controls.py` -> `audit.py`; `real_bundle.py` uses existing
`dependency_runtime.py` profile and `bundle.py` verification. Bootstrap uses
`bundle.py`, `real_bundle.py`, `private_socket_controls.py`, `audit.py`,
`network_probe.py`. Direct mode alone reads `private_host_payload.py`. Go uses
`private_host_overlay_test.go` as an external overlay against existing
`source/server/internal/googleworkspace` tests and real owned-host API. No
scratch-source import is required. System dependencies are Darwin libproc,
`/usr/bin/sandbox-exec`, Perl, true, touch, /dev/null, /bin/sh and /bin/bash;
Go remains `/opt/homebrew/bin/go` with offline module/sumdb and local toolchain
settings. Go cache/temp and all new journals are in fresh output, not source.
The explicit evidence may reference existing external anchored experiment bytes;
those temporary paths are not a portable installation.

## Predicate and security boundary

`audit.py` inventories all Darwin PROC_PIDLISTFDS entries with growing capacity,
rejects errors, malformed counts and bounded overflow, and requires exactly
0–5 both initially and finally. It validates /dev/null directions, separate
directional FIFO fd4/5, inheritable read/write AF_UNIX stream listener fd3,
trusted expected path/owner/mode, stable pathname inode, and empty nonblocking
accept (EAGAIN). It never silently closes extra fds. Assertions must remain on.
Bootstrap derives the expected path from checked cwd and independent trusted
argv authority root, audits before bundled execution and again before exec.
This is trusted-parent checking, not pathname-to-kernel-object inode proof under
hostile rebinding, same-UID malicious-parent authentication, or product hardening.

Preflight rejects fd90 socket/pipe, missing expected listener, a **valid alternate
listening path** (explicit getsockname mismatch witness), and reversed pipe
access. System touch executes only for exact roles. Unit tests cover growing
inventory, malformed results/overflow and malformed fd sets. These do not claim
exhaustive descriptor fault or race coverage.

The profile remains exactly `real_bundle.profile(root)`; no inherited-network
exception. Existing mode-specific literal shell startup or direct payload reads
remain unchanged. System controls run first, then shell and direct sequentially,
including exact-mode credential-shaped NONSECRET reads, writes, IPv4/IPv6
TCP/UDP bind/connect/send, Unix endpoints, positive exec, and anonymous socketpair.
Queued inherited listener accept is a deliberate positive control: sandboxing
does not revoke inherited capability. No socket-creation denial or inherited
connected-TCP-send revocation is claimed. Target env has only private HOME/TMPDIR,
PATH=/NONEXISTENT, LC_ALL=C; cwd is bundle dependencies.

## What installed modes establish

* **Shell:** unchanged relocated launch/entry, private READY, MCP initialization,
  five-tool fixture catalog, disconnect admission rejection and owned cleanup.
  No synthetic resource sequence or live HTTPS request occurs in this mode.
* **Direct:** unchanged entry through an external import hook replacing only
  httplib2's HTTPS connection class. Real Http.request, strict request/send-budget
  wrappers and dispatch remain. Synthetic final request checks identity,
  destination and bearer, with success 1, terminal 401, success 3, terminal reset,
  success 5 and one host resolver attempt per call. No real DNS/TCP/TLS is tested;
  connect uses a sentinel. This is case-bounded no-replay evidence, not universal
  replay/handshake/refresh/server guarantees. Missing-scope branch is unregistered.
* Both modes reject admission already waiting across disconnect without late
  metadata encoding. Close twice and generation cleanup do **not** prove graceful
  EOF: production may kill/reap after its 250 ms wait; no child wait status or
  EOF acknowledgement is observed. Owner-exit/startup races remain untested.

The catalog is an anchored historical **five-tool snapshot**, not the current
broader 15-tool adapter inventory, product policy, or coverage of all services.
Point-in-time hashes/modes and an external assembly anchor establish unchanged
experiment bytes, not OS immutability or a new cryptographic upstream-provenance
attestation. Existing provenance/packaging/release dispositions remain separate.
Live accounts, native portability, production/default activation and release
approval remain outside this acceptance. See the promotion report for actual
runs, preservation qualifications and exact evidence paths.
