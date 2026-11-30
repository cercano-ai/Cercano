# Maintained private-host fixture acceptance (not activation)

## Historical original5 fixture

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
reviewed 16-tool source snapshot, product policy, or coverage of all services.
Point-in-time hashes/modes and an external assembly anchor establish unchanged
experiment bytes, not OS immutability or a new cryptographic upstream-provenance
attestation. Existing provenance/packaging/release dispositions remain separate.
Live accounts, native portability, production/default activation and release
approval remain outside this acceptance. See the promotion report for actual
runs, preservation qualifications and exact evidence paths.

## installed16 reviewed offline fixture

The [independent installed16 review](../../scratch/google-package-sixteen-host-review.md)
passed for fixture commit `866be5dfcde8` on Darwin/arm64. The separate, explicit
`source5b50eaccb8c2` snapshot uses the reviewed 8,260-member bundle and manifest
SHA-256 `a8f45e63dc8d20c40ac1ef60c3d5ec344bf6fbdf9deeecfd9bf22ceb19bd3c85`.
The [snapshot assembly review](../../scratch/google-package-sixteen-review.md)
records a separate source tar, lock and manifest; runtime and dependency tar
bytes match `original5`. The default remains `original5` at `fdc908353394`,
8,259 members, with manifest SHA-256
`113560edac39ceb459e518937ed534c827f7371744b4ca37fd019865d7e8825e`.
The assembly review's discovery-only result is separate from installed execution.

| Fresh review run | Shell | Direct |
| --- | --- | --- |
| Normal | PASS: 1 full-grant + 1 reduced-grant subtest; 7.051 s package | PASS: 4 full-grant + 1 reduced-grant subtest; 16.069 s package |
| Race | PASS: 1 full-grant + 1 reduced-grant subtest; 8.163 s package | PASS: 4 full-grant + 1 reduced-grant subtest; 16.990 s package |

Each run did preflight, then shell, then direct, using separate output/cache
paths for normal and race. Both preflights reached the target with the exact
0–5 descriptor set and rejected all five negative cases before target execution.
The separate focused oracle and package suites passed **3** and **53** tests,
respectively (not counts attached to each Go mode). The review links the exact
commands/logs and records matching input hashes, original5 mode lists and
before/after status; these are point-in-time comparisons, not a clean-worktree
or provenance guarantee.

- **Shell:** Unchanged anchored `launch`, owned private startup and MCP
   initialization, exact sixteen catalog names, stateless owner close/reap,
   generation drain and no admission on later SDK session close. No operation
   dispatch or successful MCP DELETE. The retained
   [strict DELETE failure](../../scratch/google-sixteen-host-completion/strict-delete-probe.log)
   was not rerun by the independent review.
- **Direct:** Bundled interpreter and entry with only the final `httplib2` HTTPS
   connection substituted. Each run used four fresh owned generations with four
   literals each across Tasks, Calendar, Drive, Docs, Sheets, Slides and Gmail.
   Each literal was followed by a read barrier; batch 2 also ran terminal 401
   and ambiguous reset for the Docs mutation, each followed by its own barrier.
   That is **16 literal calls + 2 extra mutation calls + 18 read barriers** per
   run in the ordered final-request journals. Go checks one host admission for
   each tested operation invocation; the barriers check the complete ordered
   final-attempt journal, including the barrier itself. The connection appends
   an `invalid` marker before admission/request validation and only replaces it
   after full validation. Each failed Docs mutation appears once per run, not
   replayed. Each direct generation fences a waiting admission before metadata
   encoding and rejects the next call. The credential history remains bounded
   at 256 entries, 64 KiB total and 8 KiB per entry.
- **Gmail oracle:** Checks the synthetic identity and bearer, route/query/scope,
   duplicate-free raw-only JSON, canonical base64url, and fixture-exact MIME
   bytes (only the shape-checked multipart boundary varies). The three focused
   tests cover MIME and identity rejection, duplicate JSON, rejected-attempt
   retention and the mutation journal sequence.
- **Both modes:** Reduced grant rejects MCP initialization; the Go negative
   does not independently assert a scope-specific error. Per-tool missing-grant
   dispatch is not exercised. Trusted-parent authority, descriptor and existing
   credential/network/socket controls are retained, not inherited-listener
   revocation or hostile-parent isolation. No real DNS/TCP/TLS or Google calls.

The driver and bootstrap recheck relocated membership, hashes and modes against
the retained anchor (before/after modes and before target execution). Runtime
resources resolve from the bundle root. Reproduction still requires the
allowlisted scratch evidence, its recorded absolute relocated bundle path,
external direct fixture files and local Darwin tools; moving the evidence
alone is not a portable install. Provider-side effects, genuine credentials,
native portability, broader lifecycle/grant/branch coverage, production/default
activation, release approval and Phase 9/10 completion remain outside this result.

## installed18 reviewed offline fixture

Independent review `task_79197e6271d5eb7fdeec5c9046bbf60b` verified the relocated
`source296248ffe9cf` fixture against manifest SHA-256
`4adf3e83359d9ac97135f04c33423a8ef97054d948eda1882f03644bd62d2912`.
[`eighteen_bundle.py`](eighteen_bundle.py) selects the fixed source snapshot;
[`eighteen_host.py`](eighteen_host.py) extends hash-guarded installed17 templates
in scratch. Assembly's discovery-only pass is not an installed execution pass.

Only the retained sequential installed normal and race passes are credited
(`scratch/i18-final.dSm1jZoq/normal.log` and `race.log`, respectively). Each ran
socket preflight, then shell, then direct. Times below are Go package times.

| Retained run | Shell | Direct |
| --- | --- | --- |
| Normal | PASS (6.489 s) | PASS (6.697 s) |
| Race | PASS (9.712 s) | PASS (7.577 s) |

An earlier launch failed the exact descriptor gate: observed 0–6, expected
0–5. Later retained runs matched the unchanged gate; the cause of the extra
descriptor is unknown. This does not turn the historical failure into a pass.

- **Shell:** exact 18-tool catalog; no tool dispatch.
- **Direct:** synthetic final HTTPS observed one `addSheet` with the verbatim
  title `  Résumé 📊  ` (including two spaces at each end). A separate ambiguous
  response-loss case recorded one attempt with no replay.
- **Both modes:** omitting `https://www.googleapis.com/auth/spreadsheets`
  prevented MCP initialization; no per-call missing-grant behavior was tested.

The reviewer freshly passed 9 policy, 2 serializer and 44 MCP tests. The fresh
installed Go attempt could not run offline because the isolated module cache
lacked required modules (`GOPROXY=off`). It is not an independent installed
normal or race pass. No live Google access, `installed19` result, support-count
change, default activation, or release approval is claimed.
