# Disposable macOS Keychain developer probe

**One explicitly approved live trial passed on 2026-11-28 after parent and independent safety review.**
This fixture is only an unsigned, uninstalled developer executable using the
installed SDK's Security.framework C APIs. It does not implement shipped identity,
Go/cgo or .NET/P/Invoke interop, private-key signing, mTLS, enrollment, consent, or
production authentication. It does not test stable signing/upgrade access.

The user specifically authorized disposable synthetic credential CRUD, not access
to existing credentials, permission changes, or automatically approved prompts.
`AGENTS.md` and `efforts/cua-computer-use-integration/local-auth-direction.md` were
read; the direction's production and native-test gates remain unresolved. This
fixture does not change those documents or production code.

## Commands (from worktree root)

```sh
# Safe default is also compile-only. Neither command accesses a credential store.
python3 verification/computer-use-keychain/run.py --compile-only
python3 verification/computer-use-keychain/run.py --self-test

# LIVE: requires explicit approval for each trial and review of this fixture.
python3 verification/computer-use-keychain/run.py --run-approved
```

Requires a current macOS developer environment with Python 3, Xcode `xcrun`, and
Security/CoreFoundation SDKs (uses APIs available on macOS 10.11+, verified only
against the installed current SDK). No dependency downloads, signing, installation,
network, desktop automation, `security` CLI, or host credential probe. The binary
is built into a fresh owned temporary directory and removed after the command.
The harness disables child core dumps, uses `-std=c11 -Wall -Wextra -Werror`, and
bounds SDK discovery/compiler discovery/build to 10/10/30 seconds. The optional
child probe gets 10 seconds for synthetic tests or 20 seconds live, followed by
5 seconds cooperative termination grace before forced termination. It targets
only the child process group it created, never existing processes.

## Safety and result contract

- Two cryptographically random UUIDv4 names, generated with `uuid_generate_random`,
  give independent service/account selectors under `cercano.computeruse-test`.
  The class is always `kSecClassGenericPassword`; synchronization is explicitly
  false. The default user Keychain search/storage path is used, not an explicitly
  opened alternate store or Data Protection Keychain. No ACL, access group,
  accessibility policy, entitlement, permissions, or search-list changes are made.
- Before **any SecItem call**, save the process-wide interaction state, call
  `SecKeychainSetUserInteractionAllowed(false)`, and read it back. Failure or an
  enabled readback blocks all store calls. Every query/add dictionary additionally
  carries `kSecUseAuthenticationUI = kSecUseAuthenticationUIFail`. No fallback drops
  either protection, unlocks the store, retries with UI, or approves a prompt.
  SDK-documented no-UI controls are the basis for this probe; this is not empirical
  proof of every OS/security-agent behavior. If a prompt nevertheless appears,
  do not approve it; stop and report the platform behavior.
- Assert exact missing-before without requesting data; a collision blocks without
  reading that item's credential. Add only once; **only successful Add establishes
  ownership**. Duplicate or any other failed Add never causes update/delete.
- Generate two 32-byte synthetic values in memory. After create, read only the
  exact item and assert byte equality; update only its data and assert readback;
  delete that exact owned item; assert missing-after. No enumeration, broad
  selector, existing-item replacement, imported credential, real key, or value
  output. Only numeric OSStatus, fixed categories, phase/match results and public
  test selectors are printed. Only `errSecItemNotFound` counts as absence.
- One exit funnel attempts exact-selector deletion for an owned item after any
  lifecycle failure, then restores and verifies the saved interaction state.
  SIGINT/SIGTERM handlers only set a flag; native calls return to the normal
  cleanup funnel. A failed deletion prints `RESIDUAL` plus exact service/account,
  class and synchronization selectors. There is no automatic subsequent cleanup
  run, broad delete, or permission change. Retain those selectors for parent review.
- Public selectors are flushed **before Add**, so a harness timeout/crash leaves
  identification evidence. A native API may block despite no-UI settings; forced
  termination, crashes, power loss, and the small success-to-ownership bookkeeping
  window can leave an item behind. A timed-out run is indeterminate, never PASS;
  harness output warns to retain selectors even when no residual line was emitted.
  Do not rerun to clean old items: each execution uses fresh names. No design can
  guarantee cleanup or restoration after SIGKILL; interaction state is process-local.
- Same-login hostile modification/replacement of these unpredictable selectors is
  outside this bounded test's threat model. Exact selectors do not prove continuity
  against such an attacker. No claim of per-executable isolation or atomic CRUD.
- Mutable source buffers are cleared; returned and created immutable CFData copies
  are released. Complete zeroization, crash-diagnostic secrecy, and OS-internal
  memory erasure are not promised. Values never enter argv, environment, plaintext
  files, diagnostics, application IPC, or network via this fixture. Native
  Security.framework service communication and Keychain persistence are the
  explicit purpose of the live test.

`--self-test` runs the same lifecycle against an in-memory backend: happy path,
duplicate Add (zero deletes), read denial, update interaction-required, cleanup
failure/residual, and preexisting collision (zero deletes). It performs **no SecItem
or interaction-control calls** and is not evidence of native Keychain behavior.

## Installed SDK source check and validation

Inspected the headers under the SDK returned by `xcrun --show-sdk-path`:
`/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX.sdk`.
Relative to `System/Library/Frameworks/Security.framework/Headers`:

- `SecKeychain.h:634–651`: Set/GetUserInteractionAllowed, Boolean state and OSStatus;
  the setter disables optional user interaction. Deprecated since macOS 10.10.
- `SecItem.h:1016–1052,1062–1081`: authentication-UI controls, fail returning
  `errSecInteractionNotAllowed`, and macOS 10.11 availability. The fail constant
  is deprecated in the current SDK. The nearby legacy no-authentication-UI flag
  explicitly does not suffice for legacy Keychain, so it is **not** used alone.
- `SecItem.h:1178,1227,1246,1277`: CopyMatching/Add/Update/Delete signatures.
  `:1238–1242` allows only real attributes in the update dictionary; this probe
  updates only `kSecValueData`. `:1259–1275` warns Delete defaults to all matching
  items, hence the mandatory full random exact selectors on every deletion.

Intentional deprecation warnings are locally suppressed only around the two
interaction wrappers and the fail-flag helper. All other warnings are errors.
Compile-only and synthetic validation passed on this SDK during implementation.
## Approved live result — 2026-11-28

Parent ran `python3 -B verification/computer-use-keychain/run.py --run-approved`
once after code review. Exit 0; build and run completed in 324 ms:

- Interaction state save, disable and disabled-state verification: success.
- Missing-before: `errSecItemNotFound` (-25300).
- Create, exact created-data readback, update and exact updated-data readback: success.
- Delete: success; missing-after: `errSecItemNotFound` (-25300).
- Interaction state restore and restored-state verification: success.
- Final result: PASS; no residual item reported. No credential values emitted.

This proves one disposable native lifecycle with no-interaction controls enabled,
not behavior when an OS prompt would otherwise be required. Locked-store behavior,
OS failure-path cleanup, shipped-binary access, cross-process Go/.NET access,
production authentication and permission readiness remain unverified.
