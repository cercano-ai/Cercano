# Prepare an isolated Workspace runtime

Run `prepare_private.py` from the maintained checkout (the working directory
does not matter). Use Python 3.9+ on POSIX with local `git` and `patch`.
Preparation does not install dependencies, run the generated runner, or start
Workspace. Use a clean environment with private `HOME` and `TMPDIR`, and an OS
sandbox that denies networking and writes outside the stage. Keep the
integration source, upstream clone, and runner input read-only during preparation.

1. Create a fresh, caller-owned mode-0700 stage with `mktemp -d` and set `umask 077`.
   Create a mode-0700 runtime directory inside it, or use the stage itself as
   the runtime. Use canonical absolute paths (e.g. start from `pwd -P`).
2. Use a trusted integration source directory from the intended repository
   revision (`source/server/integrations/google_workspace`, either from the
   maintained source or archived into the stage). Provision a clean private
   clone in `$runtime/upstream` from existing local Git objects, detached at
   `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. Copy the cached pinned
   `offline_runner.py` into `$runtime/offline_runner.py` (SHA-256
   `2a2095a83313dd59fa3442ba821cb46bd81f0de3c51c7e6196704b796bc4a649`).
   For example, clone the cached upstream checkout with `git clone --no-hardlinks`
   and then check out the pin. Do not copy either prepared output or invoke the
   shared preparation command.
3. Inside the offline sandbox, set `repo`, `stage`, `runtime`, and `integration`
   to the absolute paths selected above, and run:

   ```sh
   GIT_OPTIONAL_LOCKS=0 python3 -I -B \
     "$repo/verification/google-workspace-private/prepare_private.py" \
     --stage "$stage" --runtime "$runtime" --integration "$integration" \
     --upstream "$runtime/upstream" --offline-runner "$runtime/offline_runner.py"
   ```

The pinned implementation expects the two named runtime inputs at those exact
paths. It still checks the clean checkout, committed blobs, manifest, runner
hash, and exact patch application. The wrapper checks both fixed outputs
(`strict-copy` and `upstream_strict_runner.py`) before loading the preparer.
It rejects stages that overlap the shared runtime, output roots outside the
stage, aliased roots, and pre-existing outputs (even dangling links). It does
not remove existing outputs. The runtime is locked against other invocations
of this wrapper, but the wrapper is not a sandbox: use a trusted local
filesystem and do not let other processes modify or remap the stage. If
preparation fails after starting generation, use a fresh stage for the next run.

## Verification

From the repository root, the unit tests use synthetic files and no network,
Git checkout, or shared runner:

```sh
python3 -B -m unittest discover -s verification/google-workspace-private -p test_prepare_private.py
python3 -O -B -m unittest discover -s verification/google-workspace-private -p test_prepare_private.py
```

A fresh-stage smoke test on Darwin used an archive of the integration at
`5d36305b92ff20e2429a2ee984ead18a8859cbb0`, a private clone of the cached
upstream pin, and a copy of the cached runner. The OS sandbox denied all
networking, writes outside the fresh stage, and writes to the three inputs.
All pinned patches applied; both outputs were generated. A second invocation
refused the existing output and left both digests unchanged:

| Output | SHA-256 |
| --- | --- |
| `strict-copy` (420 files; sorted relative POSIX path, NUL, raw SHA-256 per file) | `ecb54c6ce033a2075d73b48bfdc7fef160984f3e5b4e9a8e70dbfc542fd4cbff` |
| `upstream_strict_runner.py` | `428f673be399076dddbb09966bb7b7c1b1f6886918a57ff8fa8a83f070990356` |

The temporary stage was removed. No generated runner, Workspace service,
account, or credentials were used in this smoke test.
