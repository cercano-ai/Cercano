# Bounded macOS session observation probe

Not a production authentication adapter. No production auth changes.

## Reproduce

From the worktree root, with installed Python 3, Xcode compiler and macOS SDK:

```sh
python3 verification/computer-use-session/run.py
```

No package downloads/installations, credentials, configuration changes, input,
screenshots, lock/logout/session switching or credential-store access. Links only
installed system frameworks/libbsm. Build output is locally ignored by `.gitignore`.
The runner limits SDK lookup to 10 seconds each, compilation to 30 seconds and
the two-process native probe to 15 seconds. Each command gets a newly owned process
group. On timeout or a caught Python exception, the runner kills that group and
reaps its direct subprocess; it cannot reap the forked grandchild itself. Default
SIGTERM does not enter that cleanup handler. The C fixture forks one client;
the parent serves one filesystem Unix socket. A random mode-0700 directory under
`/private/tmp` contains its mode-0600 socket. Cleanup removes only that owned
directory, never an existing endpoint. Normal execution waits for its child.
There is no remote listener or production service invocation.

## Predictions recorded before execution

- Related processes should normally return same-user, same-audit-session peer
  tokens in both directions, with exact `sizeof(audit_token_t)` returned size.
- Own `getaudit_addr` and caller `SessionGetInfo` may expose matching IDs; this is
  only an observation. GUI dictionary may be NULL in a non-GUI execution context.
- Zero/short requests may fail or succeed with truncated sizes. Oversized requests
  may succeed with the exact token size. Every non-exact requested/returned size
  must be rejected before conversion; actual OS results will be reported.
- An unknown option and an unconnected socket may fail; exact errno is not assumed.

## Probe boundaries / supported contract

The installed SDK declares `LOCAL_PEERTOKEN` as retrieving a peer audit token.
`audit_token_to_euid` / `audit_token_to_asid` convert the opaque SDK token; no hand
parsing is used. This fixture converts only successful, exactly sized normal
requests. Its size gate is also tested with **synthetic** success/failure/short/
oversized inputs, clearly distinguished from kernel results. Malformed requests
use sufficiently large valid storage and never decode their results. The unknown
option and unconnected context exercise actual local failure paths, not a claim
that the installed OS lacks a documented API. Missing API behavior on other OS
versions cannot be reproduced here; non-macOS invocation explicitly blocks.

Own audit flags and Security attributes are masked to documented flags. GUI output
is strictly limited to documented UID/console-set IDs and on-console/login-done
booleans, with runtime CF type checks; no names, raw dictionaries, audit masks,
terminal addresses or raw token dumps are printed. The dictionary is released.
No state-changing session API is called.

**ASID equality is never treated as proven GUI authorization.** SDK
`Security/AuthSession.h` explicitly says related session concepts are not
necessarily congruous. `CGSession.h` describes a caller window-server dictionary,
not an authoritative peer-audit-ASID-to-GUI binding and not unlocked readiness.
Even matching security IDs, graphics flags, console status and login-done do not
prove unlocked/foreground state, consent, peer GUI authority, session freshness or
race-safe invalidation. This fixture has no admission/authorization success path;
`probe=PASS` means only completion of normal bidirectional token observations.
Both endpoints share inherited context through fork, without an independent launch
or session transition. Matching IDs therefore do not test independent peer-session
discrimination. Other-user/cross-session behavior and transition races remain untested. One local
arm64/macOS run cannot establish an OS-version support matrix or Go/.NET behavior.

## Actual execution

Executed 2026-11-27 on macOS 26.5.2 (25F84), arm64, using installed
`/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk`
and XcodeDefault clang. Compilation with `-Wall -Wextra -Werror` succeeded without
diagnostics. The reproducible command exited 0. Native output (both directions):

```text
synthetic_size_gate=PASS (not OS results)
unconnected.rc=-1 errno=57 returned=32 (never decoded)
[server]
 own.euid=501 audit.rc=0 errno=0 audit.asid=100024 audit.flags=0x6030
 security.status=0 security.id=100024 security.flags=0x30
 gui.dictionary=present
 gui.uid=501
 gui.console_set=absent-or-wrong-type
 gui.on_console=1
 gui.login_done=1
 peer.rc=0 errno=0 requested=32 returned=32 exact=1
 peer.euid=501 peer.asid=100024 euid_equal=1 audit_asid_equal=1
 malformed.requested=0 rc=0 errno=0 returned=0 decode_allowed=0
 malformed.requested=31 rc=0 errno=0 returned=31 decode_allowed=0
 malformed.requested=33 rc=0 errno=0 returned=32 decode_allowed=0
 unknown_option.rc=-1 errno=102 returned=32 (never decoded)
 gui_authorization=NOT_ESTABLISHED
[client]
 own.euid=501 audit.rc=0 errno=0 audit.asid=100024 audit.flags=0x6030
 security.status=0 security.id=100024 security.flags=0x30
 gui.dictionary=present
 gui.uid=501
 gui.console_set=absent-or-wrong-type
 gui.on_console=1
 gui.login_done=1
 peer.rc=0 errno=0 requested=32 returned=32 exact=1
 peer.euid=501 peer.asid=100024 euid_equal=1 audit_asid_equal=1
 malformed.requested=0 rc=0 errno=0 returned=0 decode_allowed=0
 malformed.requested=31 rc=0 errno=0 returned=31 decode_allowed=0
 malformed.requested=33 rc=0 errno=0 returned=32 decode_allowed=0
 unknown_option.rc=-1 errno=102 returned=32 (never decoded)
 gui_authorization=NOT_ESTABLISHED
probe=PASS (observation only)
cleanup=owned temporary directory removed; probe processes reaped
```

The zero/short calls actually succeeded with insufficient returned sizes, so
success alone is demonstrably insufficient for decoding. The oversized request
returned 32 but the conservative gate still rejected its non-exact input size.
Errno 57 is `ENOTCONN`; 102 is `EOPNOTSUPP` on this installed Darwin platform.
The console-set key was not a usable documented number; no raw value or alternate
undocumented key was inspected. Unsupported availability on older macOS versions
was **not** tested. No session transition, cross-user probe, lock check or desktop
operation was performed.

### Remaining blockers

Authoritative peer-audit-session to interactive-GUI binding, foreground/unlocked
readiness, race-safe invalidation on session changes, other-user/session refusal,
and supported-version coverage remain unresolved. Go/.NET adapter integration and
Windows session/token verification are outside this fixture. None of the observed
ID equalities resolves these blockers or selects a production authorization rule.
