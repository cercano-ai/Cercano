# One independently launched macOS context observation trial

2026-11-29; worktree `/Users/bryancostanich/git_repos/cercano-ai/Cercano/wt-computer-use-components`.
**Result: partial observation / bidirectional trial BLOCKED; lifecycle and temporary-file cleanup established.** Exactly one `open` launch; no retry. No authorization/readiness conclusion.

## Preparation and predictions

Read `verification/computer-use-session/{probe.c,run.py,README.md}` before preparing the fixture. Reused only the native helper prefix before the existing `main`, not its fork-pair execution. The retained `independent.py` defaults to compilation plus synthetic checks; live execution requires `--approved-run PREPARED_DIR` and an exclusive one-attempt latch. The executed fixture is retained unchanged, including the limitations below; it is not a production adapter.

Before launch, recorded: same UID likely; IDs may match despite independent launch; GUI dictionary may be present or absent; **never authorization**. Prior ancestry reconnaissance was supplied context, not repeated here. Non-terminal launch context does not establish a headless login.

Preparation created owned mode-0700 `/private/tmp/cua-independent-6tv3w5hj`. All generated source, binary, app metadata and logs stayed there. Runtime verified owned socket mode 0600. Bundle ID was `local.cua.observation.38baf1a581ef4abd9ab62b9fa0d7fafe`, with `LSUIElement=true`, `NSPrincipalClass=NSApplication`. Client initialized AppKit with activation policy prohibited, created no windows, and never ran an application event loop or requested activation (`independent-main.inc:39-44`). No Apple Events or console-session targeting API was used.

Both native invocations install an 18-second `_exit(124)` alarm handler and ignore SIGPIPE before AppKit/socket operations; transfers handle EINTR/errors (`independent-main.inc:6-35`). Server registers `EVFILT_PROC/NOTE_EXIT` for the PID supplied by the sole private-socket client **before** releasing that client to observe/exit; it never signals that PID (`independent-main.inc:61-81`). The PID is lifecycle metadata, not an authorization binding. Runner separately waits/reaps its server and `open`; `open` is not native-app lifecycle ownership. Readiness is bounded at 4 seconds, open wait at 25 seconds, server wait at 20 seconds; failure cleanup waits/kills only directly created runner children. No broad process enumeration or discovered-PID killing.

## Exact build and launch commands

Commands below were performed from the worktree root unless absolute paths are shown. `/usr/bin/open -h` first confirmed installed options (help exits 1). The following preparation command exited 0 in about 1.3 seconds:

```sh
python3 verification/computer-use-session/independent.py
```

It executed these exact argv-equivalent commands, all exiting 0, with no compiler diagnostics:

```sh
/usr/bin/xcrun --show-sdk-path
/usr/bin/xcrun --find clang
/Applications/Xcode.app/Contents/Developer/Toolchains/XcodeDefault.xctoolchain/usr/bin/clang -x objective-c -std=c11 -Wall -Wextra -Werror -isysroot /Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk /private/tmp/cua-independent-6tv3w5hj/independent.m -o /private/tmp/cua-independent-6tv3w5hj/Observation.app/Contents/MacOS/independent -framework AppKit -framework Security -framework CoreGraphics -framework CoreFoundation -lbsm
/private/tmp/cua-independent-6tv3w5hj/Observation.app/Contents/MacOS/independent --synthetic
```

Synthetic check reported `synthetic_size_gate=PASS (not OS results)`, exiting before AppKit/socket operations. Before the live attempt, Read inspected the entire generated native source, Info.plist, manifest and runner. Manifest SHA-256 values were:

- source: `c562a04a3c4d078f9522011e199a2fadec74e46d20295b01dcf3a76918b444d7`
- executable: `9363c094901c577a3fea615853490ada56df729c9a29e3aeb0daf535fce05575`
- Info.plist: `775e5d0af0039558b23da9c3c775c7487442f2caa345ecbc2eda301d680939d3`

The runner rechecked these hashes before executing the single approved live command:

```sh
python3 verification/computer-use-session/independent.py --approved-run /private/tmp/cua-independent-6tv3w5hj
```

It independently executed the server directly, then the client through open:

```sh
/private/tmp/cua-independent-6tv3w5hj/Observation.app/Contents/MacOS/independent server /private/tmp/cua-independent-6tv3w5hj/peer.sock
/usr/bin/open -n -g -W -a /private/tmp/cua-independent-6tv3w5hj/Observation.app --stdout /private/tmp/cua-independent-6tv3w5hj/client-out.log --stderr /private/tmp/cua-independent-6tv3w5hj/client-err.log --args client /private/tmp/cua-independent-6tv3w5hj/peer.sock
```

## Limited native results

Live runner exited 1 in approximately 362 ms because bidirectional observations did not both succeed. `open.wait_exit=0`, `server.wait_exit=2`. Native results:

| Restricted metadata | Direct server | Independently launched AppKit client |
|---|---|---|
| Own effective UID | 501 | 501 |
| Own audit rc / errno / ASID / masked flags | 0 / 0 / 100024 / 0x2030 | same |
| Caller Security status / ID / masked flags | 0 / 100024 / 0x30 | same |
| GUI dictionary | present | present |
| GUI UID / on-console / login-done | 501 / 1 / 1 | same |
| GUI console-set | absent-or-wrong-type | absent-or-wrong-type |
| Peer normal rc / errno / requested / returned / exact | -1 / 57 / 32 / 32 / 0 | 0 / 0 / 32 / 32 / 1 |
| Decoded peer UID / ASID | **not decoded** | 501 / 100024 |
| Peer UID / own-ASID equality | unknown | 1 / 1 |
| Native completion | BLOCKED | PASS (observation only) |

Both emitted `gui_authorization=NOT_ESTABLISHED`. Client emitted `appkit=initialized activation_policy=prohibited windows_created=0`. Client stderr and both open logs were empty; no permission prompt/error was surfaced in tool/native output. No visual prompt inspection was performed; no screenshots/input were used.

Malformed requests were never decoded:

- Server requests 0/31/33 all failed rc=-1, errno=57, returned 0/31/33 respectively, decode_allowed=0.
- Client requests 0/31/33 all returned rc=0, errno=0, returned 0/31/32 respectively, decode_allowed=0.
- Unknown socket option: both rc=-1, errno=102, returned=32; never decoded.

Exact success/requested/returned size gating and SDK converters are inherited unchanged from `probe.c:19-21,66-98`. Restricted GUI values are runtime-type-checked; own audit/Security flags are masked (`probe.c:22-65`). No raw tokens/dictionaries/environment/names/secrets were collected.

**Important fixture limitation:** after its observation, the client sends completion then closes immediately (`independent-main.inc:83-90`). There is no second server-observation-complete acknowledgement. Thus it can close before the server's peer-token query; errno 57 (`ENOTCONN`) is consistent with this race, not proof of independent-launch token unavailability. No second launch was attempted. Client-to-server peer observation succeeded, but server-to-client token discrimination remains untested by a successful connected query. IDs matching here do not establish authorization, foreground/unlocked state, consent, session freshness, cross-user/session refusal, or race-safe admission policy.

## Exit evidence and cleanup

Server logged `client.native_exit_observed=1` from the registered kernel process-exit event, then unlinked the socket and exited 2. Client logged completion PASS before returning. Runner waited/reaped both direct children, logging `open.wait_exit=0 server.wait_exit=2`. No watchdog expiration or app PID signal occurred. This combines actual native client exit evidence with `open -W` termination, rather than inferring app death from launcher death.

The runner conservatively printed `cleanup=INDETERMINATE` and retained the directory because its `clean` predicate conflates successful observations with lifecycle evidence (`independent.py:107-111,125-130`). **That initial label was not treated as final evidence.** Reviewed the native NOTE_EXIT, client completion, direct-child waits and absence of the socket, then separately removed only the verified owned temporary directory using this exact Python command (exit 0):

```sh
python3 -c "import os,stat,shutil; from pathlib import Path; d=Path('/private/tmp/cua-independent-6tv3w5hj'); s=d.lstat(); assert stat.S_ISDIR(s.st_mode) and s.st_uid==os.geteuid() and stat.S_IMODE(s.st_mode)==0o700; server=(d/'server.log').read_text(); client=(d/'client-out.log').read_text(); assert 'client.native_exit_observed=1' in server and 'native_completion=PASS (observation only)' in client; assert not (d/'peer.sock').exists(); print('cleanup review: native NOTE_EXIT=1; native client completion=PASS; peer.sock absent; prior tool evidence open.wait_exit=0 server.wait_exit=2 (both waited/reaped); no app PID signals'); shutil.rmtree(d); print('owned temporary directory removed; exists='+str(d.exists()))"
```

Output ended `owned temporary directory removed; exists=False`. Source line inspection also executed `/usr/bin/nl -ba verification/computer-use-session/independent-main.inc` (exit 0).

No existing probe/spec/plan changed. No admission implementation, screenshots, input, credentials/store access, installation, explicit persistent registration, SSH/network activity, configuration/permission changes, Apple Events, or git commands. Normal LaunchServices handling intrinsic to the approved `open` launch was not separately inspected or reversed. No commit. Retained fixture is compile-only by default and records the executed protocol, not a claim of race-free bidirectional observation or native authorization readiness.


## Correction and offline verification — 2026-11-29 (no second live trial)

The preceding sections are the historical initial attempt, not a corrected pass.
Their statements that the executed fixture was retained unchanged describe that
attempt; the checked-in fixture has now been corrected as described here.
**Initial bidirectional observation remains BLOCKED.** No AppKit initialization,
`open`, live server/client session run, or retry was performed in this correction.

Before editing the protocol, a deterministic, anonymous socketpair-only probe
forced the client to send completion and close, consumed that completion on the
server, then queried `LOCAL_PEERTOKEN`. SDK `sys/un.h` confirmed option `0x006`.
It exited 0 and printed `LOCAL_PEERTOKEN forced_close_then_query: errno=57 ENOTCONN`.
This demonstrates the fixture failure mechanism, not a successful independent
session query or authorization result. Exact minimal reproduction on macOS:

```sh
python3 - <<'PY'
import socket, errno
server, client = socket.socketpair()
server.settimeout(1)
client.settimeout(1)
client.sendall(b'd')
client.close()
assert server.recv(1) == b'd'
try:
    server.getsockopt(0, 0x006, 32)  # SOL_LOCAL, LOCAL_PEERTOKEN
except OSError as e:
    print('LOCAL_PEERTOKEN forced_close_then_query: errno=%d %s' %
          (e.errno, errno.errorcode[e.errno]))
    assert e.errno == errno.ENOTCONN
else:
    raise AssertionError('expected ENOTCONN')
finally:
    server.close()
PY
```

### Narrow correction

- `independent-protocol.h` now holds the actual shared byte-transfer/observation
  exchange. Server completes `observe()`, receives client completion (`d` or `f`),
  then sends server-completed ACK `a`. Client sends completion and waits for that
  ACK before closing. ACK means **finished**, not successful. Observation failure
  still permits the ACK and native exit; missing/invalid ACK fails the client.
  Preparation embeds this same header in the generated native source.
- Pre-registered NOTE_EXIT before the `g` release, no app-PID signaling, the
  18-second native watchdogs, 12-second exit-event wait, direct-child bounded
  waits, private directory/socket modes, manifest checks, and exclusive one-attempt
  latch remain. No retry was added.
- Runner separately classifies observation success and lifecycle cleanup.
  Nonzero observation status remains an exception/nonzero runner result even
  when cleanup is safe. Confirmed native NOTE_EXIT plus completed direct-child
  waits permits owned-directory removal regardless of observation exit codes.
  Missing native-exit evidence after launch retains artifacts, even if both
  direct children exited or were killed. No-launch failures can clean up after
  any direct children are waited. Finalization reclassifies after bounded waits,
  not only on the normal success path.

### Executed offline evidence and prepared artifact

```sh
python3 -B verification/computer-use-session/test_independent.py
python3 -B verification/computer-use-session/independent.py
```

Both exited 0. Final test run: **2 tests OK**, comprising 11 fake lifecycle
classification cases and 5 compiled actual-protocol socketpair modes: success,
server observation failure, client observation failure, invalid ACK, and EOF
without ACK. Fake server observation is deliberately held until client completion
is available; a separate report pipe checks that client has not returned/closed
before ACK. Tests use fake observation functions only: no native session/token
queries, AppKit, or live session launch. Harness has a 3-second alarm and each
invocation a 5-second subprocess timeout. Temporary test build directory was
removed automatically.

Preparation compiled Objective-C with `-Wall -Wextra -Werror` without diagnostics
and passed `synthetic_size_gate=PASS (not OS results)` before AppKit/socket code.
It created and retained **`/private/tmp/cua-independent-5m3sb69c`**, with generated
source, executable, Info.plist and manifest. No attempted latch/live logs were
created by preparation. Exact commands from the worktree root:

```sh
# Prepare a fresh compile/synthetic-only fixture (prints its generated directory):
python3 -B verification/computer-use-session/independent.py

# Future separately approved live run of THIS prepared artifact; NOT executed here:
python3 -B verification/computer-use-session/independent.py --approved-run /private/tmp/cua-independent-5m3sb69c
```

### Bounded setup/cleanup review and remaining blockers

Reviewed the full runner, generated-source components and restricted observation
helper prefix. All native AppKit/socket calls remain under the native alarm;
readiness, compiler discovery/build, synthetic invocation, direct-child waits,
and forced direct-child reap attempts have explicit timeouts. Early native errors
exit without retry; failure before exit registration cannot supply NOTE_EXIT and
therefore leaves launched artifacts indeterminate. The server's total 18-second
watchdog can preempt its nominal 12-second exit wait after slow setup/observation;
this is fail-closed retention, not exit evidence. Launcher death still proves
nothing about native app death. A final forced-child wait failure or filesystem
error can interrupt reporting/removal, but does not authorize artifact deletion;
no broader cleanup behavior was introduced. Preparation/setup errors before
launch can leave private build artifacts (including an already-created attempt
latch); no retry or automatic recovery was added.

**Remaining verification blocker:** corrected independent AppKit/LaunchServices
behavior and actual NOTE_EXIT cleanup are intentionally not re-tested here; a
separately approved bounded live run is required for new native evidence. There
is no compile/offline-test blocker. The synthetic probe cannot retroactively
prove a successful connected server query in the historical trial. No new
permissions, installs, network, stores, input, screenshots, or git operations.

## Corrected parent-run follow-up — 2026-11-29

Within the same user-approved disposable-process/session-query scope, the parent executed one corrected follow-up after independent review found no concrete source-level blocker and reran the offline tests (2 tests, five protocol modes, eleven cleanup classifications). This is a second explicit trial, not an automatic retry by the runner; the initial failure above remains historical evidence.

Before execution the parent checked that `/private/tmp/cua-independent-5m3sb69c/independent.m` exactly matched the reviewed source concatenation, all manifest hashes matched, and the one-attempt latch was absent. Then ran:

```sh
python3 -B verification/computer-use-session/independent.py --approved-run /private/tmp/cua-independent-5m3sb69c
```

Exit 0 in 298 ms. Both server and independently LaunchServices-launched client returned exact 32-byte peer tokens and decoded UID 501 / audit ASID 100024. Both reported own audit ASID and Security ID 100024, GUI dictionary present, UID 501, on-console and login-done true. Malformed sizes 0/31/33 returned 0/31/32 and were never decoded; unknown option returned errno 102. Client initialized AppKit with activation prohibited and zero windows. Both explicitly emitted `gui_authorization=NOT_ESTABLISHED`.

Both native completions passed. Server observed client NOTE_EXIT; server and `open -W` each exited 0 and were waited/reaped. Runner removed its owned temporary directory and reported no app PID signaling. Client stderr and launcher logs were empty. No screenshot/input, credentials, configuration, SSH, installation or permission changes were performed.

**Conclusion:** independent agent-direct and LaunchServices launch paths can be observed autonomously on this machine. They share the observed audit/security and GUI context; absence of a terminal is not proof of a distinct headless login. This is successful bidirectional observation, not authenticated desktop selection, cross-login isolation, consent, unlocked readiness, transition safety, or production admission-policy acceptance. No user-supplied SSH context was needed.
