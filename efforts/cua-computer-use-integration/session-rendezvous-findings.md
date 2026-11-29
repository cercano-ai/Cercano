# macOS session rendezvous: source-only findings

Date: 2026-11-28. Investigation only; no policy change, registration, signing, credential access, native-session API execution or desktop trial. Production admission remains disabled. This is not a requirement for an impossible atomic OS-wide lock/focus barrier: the approved spec disclaims focus-race elimination. Observable invalidation and broker-local dispatch fencing remain necessary.

## Contemporary namespace evidence

The parent directly read the installed macOS SDK `usr/share/man/man1/launchctl.1:38–72` under `/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk`:

- A user domain may exist without a logged-in user.
- `login/<asid>` identifies a user-login domain created at GUI login by its associated audit session identifier.
- `gui/<uid>` is another form targeting the associated login domain.
- GUI and user domains are explicitly **flat for Mach bootstrap name lookup**, sharing registered names while retaining discrete service sets.

Thus the manual does document an ASID association for a GUI login domain. That is stronger than mere observed numeric coincidence, but neither arbitrary ASID equality nor lookup success proves an authenticated peer's current intended desktop membership. In particular, do not infer session isolation from historical descriptions of bootstrap namespaces.

## Delegated source investigation (not runtime verification)

The completed read-only investigation additionally cited installed SDK declarations:

- `servers/bootstrap.h:50–95`: `bootstrap_check_in` and `bootstrap_look_up`; older dynamic registration/subset construction APIs are deprecated.
- `xpc/connection.h:169–206`: named Mach service connections require an advertised accessible service; activation performs lookup.
- `launchd.plist.5:163–166,260–284,332–336,633–669`: session-type restrictions, demand activation, false-by-default RunAtLoad/KeepAlive, and MachServices. Aqua is a session **type**, not a unique session identity.
- `ServiceManagement.framework/Headers/SMAppService.h:38–69,97–115,137–181,248–264`: signed bundled LaunchAgent registration, per-user context and possible approval requirements. Registration may bootstrap the job on future logins without launching its executable at login when demand-only conditions are used.
- `xpc/connection.h:772–803`: public peer code-signing requirements. Signed identity is not GUI-session identity and mandatory signed-client admission is not newly approved by this finding.

Apple TN2083 explains execution-context inheritance, but its historical architecture must not override the contemporary flat-name-lookup qualification. Framework-hosted .NET or an apphost inherits launch context; neither is itself a GUI-session-selection mechanism.

## Implications and remaining work

A registered, on-demand rendezvous is a candidate **discovery** mechanism, not yet a complete session-admission design. The existing protected socket and pinned mutual TLS still need independent trust anchors; a discovery reply must not supply replacement pins. No registration or persistent login setup is authorized by this document.

Remaining questions include a supported authenticated peer-to-selected-login-domain check, concurrent same-UID graphical-session behavior, safe launch and registration ownership, and observable readiness/invalidation. A documented login-domain ASID association is worth further investigation; no exact public query/validation composition has yet been verified here.

Readiness should start blocked, invalidate runtime attachments/queued work on observed session/permission/helper failures, and require fresh validation rather than restoring leases automatically. This is implementation direction, not approval to substitute console presence or login completion for an unlocked predicate. Native input remains disabled pending reviewed admission and readiness composition. Unrelated broker, transport and fake-backend work may continue.

## Cleanup investigation

A separate synthetic-only subprocess investigation reproduced that a worker-created transport in another process group survives worker normal exit, outer-group termination and outer-group SIGKILL. The selected engineering fix is parent-owned transport lifecycle plus an explicitly stream-only SDK exchange, preserving signal-before-reap ownership. The selected design addresses worker-death cleanup while the parent survives. The inherited-file-descriptor Go worker integration is now exercised by `verification/computer-use-observation/test_pipes.py`: a parent-owned synthetic peer exchanges messages with an exec'd Go worker using the SDK stream adapter. The offline matrix covers worker death/stall, refusal and malformed results, deadlines and cleanup failure. This is synthetic interoperability evidence, not live driver or production supervisor acceptance. It does not promise cleanup after killing the lifecycle owner, descendants escaping their group, or shared-daemon payload erasure. Implementation and tests are tracked separately.
