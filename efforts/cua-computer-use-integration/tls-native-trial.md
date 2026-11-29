# Bounded macOS TLS trial — 2026-11-29

## Scope and authorization

User explicitly approved runtime-created temporary Keychains for disposable test identities, subject to source cleanup/crash-residue review before execution. This did not authorize existing-credential enumeration, permission changes, installation, desktop activity, automatic retry, or deletion of residual Keychain artifacts.

Source review of .NET runtime v10.0.12 found that `CopyWithPrivateKey` can create a GUID-named Keychain beneath `Path.GetTempPath()`, which uses `TMPDIR`. Final SafeHandle release calls native Keychain deletion but suppresses deletion errors. Process exit/disposal is therefore not proof of deletion; crashes can leave sensitive disk-backed artifacts.

References (tag v10.0.12, dotnet/runtime):
- `src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/AppleCertificatePal.Keys.macOS.cs`
- `src/libraries/Common/src/Interop/OSX/System.Security.Cryptography.Native.Apple/Interop.Keychain.macOS.cs`
- `src/native/libs/System.Security.Cryptography.Native.Apple/pal_keychain_macos.c`
- `src/native/libs/System.Security.Cryptography.Native.Apple/pal_x509_macos.c`
- `src/libraries/System.Private.CoreLib/src/System/IO/Path.Unix.cs`

## Reviewed safeguards

Native-only owner creates an unpredictable mode-0700 directory and prints its path before spawning. Child-only TMPDIR points there; runtime is pinned to 10.0.12 with roll-forward disabled. Only public SPKI crosses fixture IPC. The parent signals its owned group before reaping and checks cooperating child witness closure. Residue inspection follows that process-cleanup barrier. Any leftover entry prevents PASS; only a successful empty directory is removed, nonrecursively. No secure-erasure or crash-cleanup guarantee is made.

Independent review found no blocking source defect. Offline verification passed Go tests/build, locked .NET restore/build (zero warnings/errors), fake callback checks and eight Python tests. Alert classification coverage was added. Those checks did not execute native TLS or Keychain operations.

## One parent-run native invocation

Command from feature worktree:

```text
python3 -B source/computeruse/scripts/verify_tls_app_interop.py --native-approved
```

Exit **1**, elapsed **3.472 seconds**. Offline prerequisites passed. Native diagnostics progressed through mode 0 (reject), mode 2 (throw), then began mode 1 (first accept). Reaching the next loop iteration implies the preceding mode's assertions returned successfully; these are narrow synthetic checks, not independent wire capture or production acceptance. Neither accepted-case completion nor the later reconnect/unknown-client checks completed.

The .NET process emitted an unhandled `System.NullReferenceException` at:

```text
System.Net.Security.SafeDeleteNwContext.<FillAppDataBufferAsync>g__CompletionCallback|42_0
```

This is a runtime crash observation, not a proven root cause. No native retry was performed. The runtime's unhandled-exception output bypassed the fixture's caught-error diagnostics; no credential value appeared in the recorded output. Future harness hardening should bound/sanitize child stderr before any further native run.

The parent reached its confirmed-process-cleanup branch, then reported `entries_present=True`. This establishes remaining filesystem entries, not their type or contents. It does not establish secure erasure, Keychain deletion, or absence of OS-internal state.

Owned retained directory (recovery metadata only):

```text
/var/folders/9h/srsrfxw55fs2x54j3w7syc700000gn/T/cu-tls-wl9vm04d
```

No residual files were opened, enumerated as credentials, or deleted. Treat this directory as potentially containing disposable private-key material. Any cleanup must be scoped to this exact owned path after review; do not scan or bulk-delete user Keychains. No claim that normal disposal would have succeeded is warranted after this crash.

## Remaining gates

- Diagnose runtime receive-callback crash without automatic native retry.
- Review and explicitly authorize exact-path residual cleanup as needed; retain existing evidence until then.
- Bound/sanitize unhandled child diagnostics before another live run.
- Accepted TLS/application-data path, reconnect freshness, unknown-client rejection and clean runtime Keychain disposal remain unverified by this invocation.
- No production broker, signed-package identity, desktop authority, Windows or conversation-routing acceptance is established.
