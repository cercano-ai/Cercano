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

## Explicitly authorized residual cleanup — 2026-11-29

After separate user authorization, reviewed this record and the current verifier's process-cleanup barrier. Metadata-only inspection of the exact retained path above found an owned (UID 501), mode-0700 real directory containing four owned, single-link regular files, with no symlinks or subdirectories:

- `.fl69E3CDA4` — 0 bytes, mode 0444.
- `.fl7886B86A` — 0 bytes, mode 0444.
- `4f9bf39c448d48638030b9016deaf7a0.keychain` — 24,256 bytes, mode 0644.
- `7ccf4641846346fe9a788549636ca20f.keychain` — 24,272 bytes, mode 0644.

The exact-path provenance, recorded confirmed process cleanup, and owned private-directory metadata supported removal of these disposable trial artifacts. Revalidated directory and file identities/metadata, opened the directory with `O_NOFOLLOW`, and unlinked only these four named files relative to its descriptor without opening their contents. Removed the empty directory nonrecursively with `rmdir`; subsequent `lstat` returned ENOENT, confirming the exact path absent. No credential contents, existing Keychain APIs, outside-directory enumeration, live retries, native TLS, stores, desktop operations, or unrelated cleanup were performed. This confirms filesystem removal only, not secure erasure or absence of OS-internal state.

## Separately approved rerun after managed lifetime fixes — 2026-11-29

The user explicitly approved one rerun after checkpoint `131c07bb7437`. The same command above exited **1** after **5.18 seconds**. Go fixture tests/build, locked .NET build (zero warnings/errors), managed fake checks, and nine Python tests passed before native execution.

The native owner reported `entries_present=True` and retained this exact directory:

```text
/var/folders/9h/srsrfxw55fs2x54j3w7syc700000gn/T/cu-tls-8hn1gz72
```

The current verifier emits that presence check on failure only after its cooperating-process cleanup barrier is confirmed. This is process-cleanup evidence, not Keychain disposal or secure erasure. No entry names, types, or contents were inspected by the parent assistant; no residual files were deleted. Treat the directory as potentially containing disposable private-key material.

Native stderr was discarded by the hardened owner. No per-mode output or native failure stage appeared in this run, so the result does **not** establish recurrence of the earlier null dereference, successful callback rejection, or any accepted-connection progress. The managed lifetime fix is not proven to resolve the native failure. No automatic retry was performed. Further native execution or residual deletion requires separate authorization.

### Separately approved residual cleanup — 2026-11-29

The user approved metadata-only inspection and removal of this rerun's exact directory. Four immediate entries were identified as current-user regular, non-symlink, single-link files. The delegated cleanup removed one and conservatively stopped on a directory-check change. The parent then reopened the exact directory without following symlinks, verified UID/private mode and stable device/inode/type/mode identity against the held descriptor, and verified each remaining file's identity, link count, size and timestamps before descriptor-relative unlink. Three remaining regular files were removed; the empty directory was removed nonrecursively. Final `lstat` returned `ENOENT`.

No file contents or credentials were read, and no TLS retry or native credential-store API was invoked. This confirms filesystem cleanup of the exact owned path, not secure erasure or absence of OS-internal state. The native failure remains unexplained.

## Approved close-barrier trial — 2026-11-29

After explicit user approval, the parent ran exactly once:

```text
python3 -B source/computeruse/scripts/verify_tls_app_interop.py --native-approved --accepted-close-barrier
```

The command exited 1 after 9.769 seconds. Offline Go checks/build, locked .NET restore/build (zero warnings/errors), managed fake checks, and 16 Python tests passed. Native output was:

```text
diagnostic=valid last=complete mode=3 event=progress
process cleanup uncertain; directory retained without inspection
```

The exact retained directory is `/var/folders/9h/srsrfxw55fs2x54j3w7syc700000gn/T/cu-tls-2nxzohfi`. It was not inspected or deleted. Treat it as potentially containing disposable private-key material. The last published transition is useful progress evidence, not an overall PASS, proof of native callback quiescence, or proof that the earlier crash is fixed. The owner did not confirm cleanup, so neither process cleanup nor temporary Keychain disposal is established by this result. No automatic retry occurred. Further native runs, process intervention, or residual inspection/removal require separately bounded authorization. Offline investigation of the cleanup-reporting path is separate from this native evidence.

## Remaining gates

- Diagnose runtime receive-callback crash without automatic native retry.
- Bound/sanitize unhandled child diagnostics before another live run.
- Accepted TLS/application-data path, reconnect freshness, unknown-client rejection and clean runtime Keychain disposal remain unverified by this invocation.
- No production broker, signed-package identity, desktop authority, Windows or conversation-routing acceptance is established.
