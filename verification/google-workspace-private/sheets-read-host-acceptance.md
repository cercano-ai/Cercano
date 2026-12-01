# Offline Sheets values-read host acceptance

`TestGoogleSheetsReadHostAcceptance` is opt-in and exposes only the bounded
`gsheets.sheets_tools.read_sheet_values` capability. It uses the real strict
agent permission loop, scoped OAuth RPC fixture, lifecycle manager, private
MCP runtime, decorated Sheets tool, and pinned static discovery. Only the
final resource HTTPS connection is synthetic. It does not change the common
fixture matrix, the support ledger, or default activation.

The test checks zero sends on permission and preflight denial, and that the
literal `spreadsheets.readonly` scope cannot be replaced by the write scope or
omitted by the issuer. The approved ordinary read sends exactly one bodyless
values GET and renders a cell URL without following it. A cell error adds
exactly one bodyless detail GET for the same A1 rectangle with the fixed field
mask; a mismatched detail response fails closed. Disconnect drains the private
generation and a retained tool handle fails without another send. Attempt
entries are recorded before wire validation, including blocked out-of-band
network attempts; the separate validated-action journal contains only fixed
synthetic request metadata. Neither journal contains credentials or cell data.

## Candidate evidence (not maintained-source acceptance)

Both normal and race passed sequentially and without skips on darwin/arm64
with Go 1.26.3, using the isolated `scratch/sheets-host.xiaa0WPH` stage. The Go
test checked the bound SHA-256 manifest and exact source-file inventory of
`scratch/sheets-calendar.RqifyQ05/candidate`; the Python fixture checked the
prepared package and pinned discovery against that source. The offline runner
blocked external networking and writes to the candidate and shared runtime.
Local evidence: `candidate.log`, `normal.log`, and `race.log` under
`acceptance.nXWJ63ku` in that stage. Both test logs show the parent and all six
subtests passing, with no skip or race report. This says nothing about whether
the maintained integration is checkpointed or passes acceptance.

## Maintained-source acceptance — PASS

Checkpoint: `fdd307bdfa64bc33824fe03fbdbe6c0e5ea85e58` (`feat(google): support bounded read-only Sheets ranges`) on `feat/google-workspace-oauth-foundation`. The integration subtree was clean before preparation and before/after the test sequence. All 42 integration files matched their checkpoint Git blobs byte for byte. The Go acceptance harness and Python fixture were existing, untracked worktree inputs, not part of that checkpoint; their SHA-256 values were unchanged across the run:

- `source/server/internal/server/google_sheets_read_acceptance_test.go`: `3bde3509e7b6223b1a22233f818f8d04ab7e39fef99cf365cca714557c25658b`
- `verification/google-workspace-private/sheets_read_acceptance_fixture.py`: `204ef628565f50151c174170e6a5fa6f2e908bfd43c4eeeb8e2649f89709edd5`

Ran on darwin/arm64 with Go 1.26.3 and CPython 3.13.9 in a fresh owned mode-0700 `scratch/sheets-host.l5RawfdI` stage. `provision.sh` in that stage records the local clone and detached upstream pin `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`, the independent CPython copy and `uv sync --frozen --offline` from a private copy of the cached dependencies, and the checkpoint byte check and redirected preparation. The first inventory check stopped before preparation because it counted three pre-existing ignored CPython 3.14 cache files. The `prepare-only` rerun excluded just those unused cache files without modifying the worktree, checked the exact source inventory and bytes, and prepared a previously absent `strict-copy`. Preparation verified the clean upstream pin and applied the four patches without fuzz or offsets. The acceptance fixture checked the prepared tool/helper and strict package bytes, the pinned Sheets v4 discovery digest, and FastMCP/Uvicorn versions.

Commands (from the worktree root; the two sandbox profiles and scripts are retained in the stage):

```sh
repo=$(pwd -P)
stage="$repo/scratch/sheets-host.l5RawfdI"
shared="$repo/scratch/google-upstream-runtime"
provision() {
  env -i PATH=/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin \
    HOME="$stage/home" TMPDIR="$(cat "$stage/tmp-path")" \
    /usr/bin/sandbox-exec -D SOURCE="$repo/source" -D SHARED="$shared" \
    -f "$stage/prepare-offline.sb" /bin/bash "$stage/provision.sh" \
    "$repo" "$stage" "$shared" "$@"
}
provision > "$stage/provision.log" 2>&1  # initial inventory stop described above
provision prepare-only > "$stage/prepare.log" 2>&1
/bin/bash "$stage/run-maintained.sh" > "$stage/summary.log" 2>&1
```

The runner used `CERCANO_SHEETS_READ_SOURCE=maintained` and ran these commands sequentially under the fixture-only network barrier:

```sh
go -C "$repo/source/server" test -p=1 -parallel=1 -count=1 -v -run '^TestGoogleSheetsReadHostAcceptance$' ./internal/server
go -C "$repo/source/server" test -race -p=1 -parallel=1 -count=1 -v -run '^TestGoogleSheetsReadHostAcceptance$' ./internal/server
```

| Run | Log in stage | Result |
| --- | --- | --- |
| Normal | `maintained-normal.log` | Parent and all six cases passed; package elapsed 10.043 s |
| Race | `maintained-race.log` | Parent and all six cases passed; package elapsed 10.050 s; no race reported |

Both logs identify the maintained integration and contain seven PASS lines and zero skips. The six cases were `ordinary`, `cell-error`, `malformed-detail`, `invalid-range`, `write-scope-is-not-readonly`, and `issuer-withheld-readonly`.

**Limits:** The sandbox denied all network during preparation and permitted only fixture loopback and Unix sockets during tests. Both profiles denied writes to the source and shared runtime. The tests used synthetic credentials and resources only; no live Google calls, browser/keychain acceptance, installed-package or release acceptance, wider Sheets permissions, or other platform coverage is established. A clean race run is evidence for this test execution only. No changes were committed.

## Rerun against the maintained checkpoint

Run these steps from the feature worktree root **after** the integration is
checkpointed. Record the actual maintained revision and keep its integration
subtree clean. Do not point the maintained run at the candidate strict copy,
or invoke the default shared preparation.

1. Provision a fresh, owned mode-0700 `scratch/sheets-host.*` stage (`stage`,
   absolute path). Use already-cached offline inputs: put the pinned, clean
   upstream checkout in `stage/upstream` and an independent CPython 3.13
   installation and dependency venv in `stage/python` and `stage/venv`.
   Use the project’s pinned dependencies; the fixture checks the Sheets v4
   discovery digest and the FastMCP/Uvicorn versions. The venv's interpreter and
   base prefix must resolve inside `stage/python`; a copied venv with a link or
   `pyvenv.cfg` still pointing at a different tree does not qualify. These
   directories must be private, not symlinks. Leave `stage/strict-copy` absent.
2. Prepare only into that stage. Use the checkpoint's preparation code with
   its paths redirected explicitly; `offline_runner.py` is an input to that
   preparation only, not the acceptance runner:

   ```sh
   set -eu
   umask 077
   repo=$(pwd -P)
   integration=source/server/integrations/google_workspace
   git rev-parse HEAD
   test -z "$(git status --porcelain --untracked-files=all -- "$integration")"
   test ! -e "$stage/strict-copy"
   test ! -L "$stage/strict-copy"
   cp "$repo/scratch/google-upstream-runtime/offline_runner.py" "$stage/offline_runner.py"
   # Preparation needs only local git objects, files, and patch(1).
   printf '%s\n' '(version 1)' '(allow default)' '(deny network*)' \
     '(deny file-write* (subpath (param "SOURCE")) (subpath (param "SHARED")))' \
     > "$stage/prepare-offline.sb"
   GIT_OPTIONAL_LOCKS=0 /usr/bin/sandbox-exec \
     -D SOURCE="$repo/source" -D SHARED="$repo/scratch/google-upstream-runtime" \
     -f "$stage/prepare-offline.sb" \
     "$stage/venv/bin/python" -I -B - "$repo/$integration" "$stage" <<'PY'
   import runpy
   import sys
   from pathlib import Path

   source, stage = map(Path, sys.argv[1:])
   assert stage.parent == source.parents[3] / 'scratch' and stage.name.startswith('sheets-host.')
   prep = runpy.run_path(str(source / 'upstream_prepare.py'))['main']
   prep.__globals__.update(BASE=source, ROOT=stage)
   prep()
   PY
   ```

3. Run first normal and then race under a network barrier permitting only
   local fixture RPC and Unix sockets. This macOS example assumes an already
   populated Go module cache and a **short**, private, ACL-free local `TMPDIR`
   for Unix socket paths. Never run the two test processes concurrently.

   ```sh
   : "${TMPDIR:?set to a short, ACL-free private directory}"
   export TMPDIR
   export GOMODCACHE=$(go env GOMODCACHE)
   export GOCACHE="$stage/go-cache" HOME="$stage/home"
   export GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local GOWORK=off GOENV=off
   export CERCANO_SHEETS_READ_PREPARED="$stage" CERCANO_SHEETS_READ_SOURCE=maintained
   mkdir -p "$HOME"
   cat > "$stage/acceptance-offline.sb" <<'SB'
   (version 1)
   (allow default)
   (deny network*)
   (allow network-bind (local ip "localhost:*"))
   (allow network-inbound (local ip "localhost:*"))
   (allow network-outbound (remote ip "localhost:*"))
   (allow network* (local unix-socket) (remote unix-socket))
   (deny file-write* (subpath (param "SOURCE")) (subpath (param "SHARED")))
   SB
   run_acceptance() {
     /usr/bin/sandbox-exec -D SOURCE="$repo/source" \
       -D SHARED="$repo/scratch/google-upstream-runtime" \
       -f "$stage/acceptance-offline.sb" \
       go -C "$repo/source/server" test "$@" -p=1 -parallel=1 -count=1 -v \
       -run '^TestGoogleSheetsReadHostAcceptance$' ./internal/server
   }
   run_acceptance > "$stage/maintained-normal.log" 2>&1
   run_acceptance -race > "$stage/maintained-race.log" 2>&1
   for log in "$stage/maintained-normal.log" "$stage/maintained-race.log"; do
     grep -F 'Sheets host acceptance source: maintained integration' "$log"
     test "$(grep -cE '^ *--- PASS: TestGoogleSheetsReadHostAcceptance(/| )' "$log")" -eq 7
     if grep -n -e '--- SKIP' -e 'WARNING: DATA RACE' "$log"; then exit 1; fi
   done
   ```

Only record maintained-source acceptance when the checkpoint and both
non-skipped results are recorded together. No live Google calls are needed.
