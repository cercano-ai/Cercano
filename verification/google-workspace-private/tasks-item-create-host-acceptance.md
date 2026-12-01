# Offline `manage_task` create host acceptance

This opt-in test exercises the host OAuth RPC and lifecycle, strict agent
permission loop, owned private MCP generation, and pinned Tasks implementation.
OAuth and the final HTTPS connection are synthetic; no real Google endpoint,
account, credential, or native credential store is used. This is host evidence
for explicitly selected `manage_task` create, not `manage_task_list`, default
activation, installed-package, live Google, or release evidence.

| Case | Required evidence |
| --- | --- |
| `approved-create` | The permission prompt binds the exact tool and arguments. Denial leaves all journals empty. One approval produces exactly one `POST https://tasks.googleapis.com/tasks/v1/lists/offline_List-123/tasks?alt=json` with only `{"title":"Synthetic task item"}`. The result contains the item, not the injected notes/link. |
| `ambiguous-reset` | The synthetic connection journals the attempt **before** validating the request, so even an invalid replay would count. The exact POST is validated once, then response acquisition resets once. The host reports `tool reported an error`; the separate journals prove one attempt and no replay. Denial still sends nothing. |
| `readonly-is-not-write` | OAuth connects on the requested read-only grant; private startup fails with `ErrScopes` because the literal `tasks` write grant is missing. No transport, registration, or resource attempts. |
| `issuer-withheld-write` | OAuth itself ends `insufficient-grant` when the issuer omits requested write access. The credential record stays unchanged and startup remains blocked. No transport, registration, or resource attempts. |

In both send cases, client disconnect removes local credentials and discovery,
drains the generation, and an approved call through the retained stale handle
fails without growing any journal.

## Reproduce from committed source

From the repository root, with Bash and `scratch/` present:

```sh
set -euo pipefail
umask 077
pin=2a880a802904f4f420f5e6ce6e57207d8ee88bf0
stage=$(mktemp -d "$(pwd -P)/scratch/tasks-item-host.XXXXXXXX")
git archive "$pin" source/server source/enterpriseapi source/proto \
  verification/google-workspace-private | tar -x -C "$stage"
for p in source/server/internal/server/google_tasks_item_create_acceptance_test.go \
         verification/google-workspace-private/tasks_item_create_acceptance_fixture.py; do
  test ! -e "$stage/$p" && test ! -L "$stage/$p" || exit 1
  cp "$p" "$stage/$p"
done
```

Do not apply the phase-7 patch or the scratch candidate. Compare the archive
inventory and file bytes to `git ls-tree -r` at the pin before and after running:
2,249 committed blobs plus exactly the two overlays above. Their reviewed Git
blob IDs are `08681b1ed9db0c0cbef51b7bea4c06f1c540de4e` and
`09977e743cb027e08a3ab800a7730e9305b66b6a`, respectively.

Provision `$stage/scratch/google-upstream-runtime` from cached inputs only:
a clean detached local upstream clone at `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`,
private `python` and `venv` trees (CPython 3.13.9 and the pinned upstream lock),
and the cached `offline_runner.py` with SHA-256
`2a2095a83313dd59fa3442ba821cb46bd81f0de3c51c7e6196704b796bc4a649`.
Use [the upstream pins](../google-workspace-upstream/README.md#minimal-provisioning-separate-download-only-preparation)
with offline provisioning; do not copy prepared outputs. If relocating a cached
venv, rebind its interpreter links and `pyvenv.cfg` to the private Python tree.
Stage and runtime directories must be owned by the runner and mode 0700.

Use a clean environment, private `HOME`, and an OS sandbox permitting only
loopback and Unix sockets. Allow writes only to the stage and private temp
paths; keep archived source and the upstream clone read-only, and block host
keychain/ADC access. **Before generation**, in that sandbox, verify the canonical
absolute stage, integration source directory, runtime, upstream clone, and
runner inputs are contained in the stage; verify the venv prefix is the staged
`venv` and the interpreter and base prefix resolve under staged `python`.
Then run this one-shot wrapper with the staged venv Python (`-I -B`) and the
absolute `$stage` as its argument. It checks both output paths before invoking
the committed preparer. Never prepare from the checkout or the shared runtime.

```python
import importlib.util, os, sys
from pathlib import Path
stage = Path(sys.argv[1])
assert stage == stage.resolve(strict=True) and stage.name.startswith('tasks-item-host.')
assert stage.stat().st_uid == os.getuid() and stage.stat().st_mode & 0o777 == 0o700
base = stage / 'source/server/integrations/google_workspace'
runtime = stage / 'scratch/google-upstream-runtime'
for p in (base, base / 'upstream_prepare.py', runtime, runtime / 'upstream', runtime / 'offline_runner.py'):
    assert p.resolve(strict=True) == p and p.is_relative_to(stage)
assert Path(sys.prefix).resolve(strict=True) == runtime / 'venv'
for p in (sys.executable, sys.base_prefix):
    assert Path(p).resolve(strict=True).is_relative_to(runtime / 'python')
for name in ('strict-copy', 'upstream_strict_runner.py'):
    p = runtime / name
    resolved = p.resolve(strict=False)
    assert resolved == p and resolved.parent == runtime and not os.path.lexists(p)
    print(f'fresh contained output: {resolved}', flush=True)
spec = importlib.util.spec_from_file_location('private_prepare', base / 'upstream_prepare.py')
prepare = importlib.util.module_from_spec(spec)
spec.loader.exec_module(prepare)
prepare.BASE, prepare.ROOT = base, runtime
prepare.main()
```

For testing, also deny writes to the entire staged runtime, use a private
`GOCACHE`, a short ACL-free private `TMPDIR` (Unix sockets), and a prepopulated
read-only `GOMODCACHE`. In the same offline barrier, set `GOPROXY=off`,
`GOSUMDB=off`, `GOTOOLCHAIN=local`, `GOWORK=off`, `GOENV=off` and
`CERCANO_TASKS_ITEM_CREATE_HOST_ACCEPTANCE=1`. Run in order:

```sh
go -C "$stage/source/server" test -p=1 -parallel=1 -count=1 -v \
  -run '^TestGoogleTasksItemCreateHostAcceptance$' ./internal/server
go -C "$stage/source/server" test -race -p=1 -parallel=1 -count=1 -v \
  -run '^TestGoogleTasksItemCreateHostAcceptance$' ./internal/server
```

Require exit 0 and PASS for the parent and all four named subtests in each
run, with no skips or race reports. The fixture verifies the prepared-file
content digest (sorted relative POSIX path, NUL, raw file SHA-256 per file),
Tasks discovery, and dependency versions before exercising the tool.

## Recorded verification — 2026-12-01

Fresh stage `scratch/tasks-item-host.84BKMDbQ`, Darwin arm64, Go 1.26.3,
CPython 3.13.9. `source.pre.log` and `source.post.log` verified the 2,249
checkpoint blobs plus two overlays. `prepare.log` records both resolved,
absent output paths before generation; `prepared.log` records strict-copy
SHA-256 `ecb54c6ce033a2075d73b48bfdc7fef160984f3e5b4e9a8e70dbfc542fd4cbff`.
No shared preparation ran. The macOS sandbox denied nonessential `xcrun`
cache writes; both builds and tests still exited 0.

| Stage log | Result | SHA-256 |
| --- | --- | --- |
| `normal.log` | 5 PASS, 0 skips; 6.169 s package time | `983c37ae5f2c481d4f672bbb7b5ddf4b28074d7e1768ced191021e394abb06e9` |
| `race.log` | 5 PASS, 0 skips, no race report; 6.093 s package time | `0e749eae6d252f49fe65aa37c7efc00f8dfc3d613e12ef47137b9db67ff71afd` |
