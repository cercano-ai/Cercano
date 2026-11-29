# Bounded upstream-wheel packaging validation

## Result and boundary

On this Darwin 25.5.0 arm64 environment only, uv 0.9.13 and CPython 3.13.9
built and offline-installed the **unchanged upstream** `workspace-mcp` 2.7.1 wheel
from commit `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`.
`uv pip check` succeeded for 110 installed distributions. This is bounded package
acceptance, **not application/import/startup, live Google, release, or cross-OS
acceptance**. The wheel's `py3-none-any` tag is not cross-platform verification.

The 101 wheel members include `main.py`, `fastmcp_server.py`, `auth`, `core`, all
12 Google service packages, and `core/tool_tiers.yaml`. Metadata declares
`workspace-mcp = main:main` and `workspace-cli = core.cli:main`; neither was run.
All 101 RECORD rows have correct coverage, sizes, SHA-256 digests (except the
correctly unhashed RECORD itself), and no duplicate paths. No unexpected top-level
namespaces or test/docs material were found. Base dependency declarations and
console scripts match the archived pyproject. No packaging defect was observed
within these static checks; runtime correctness remains untested.

**This is not a strict-adapter wheel.** The strict-copy runtime/harness is separate,
was not regenerated, and contributes no patches to this artifact. Installing the
upstream wheel neither fixes upstream safety findings nor establishes strict-token
policy enforcement. Existing source-import/harness results are not installed-wheel
execution results. The existing README's historical packaging failure remains a
historical result; this later, separately authorized run supplied missing build
requirements without changing upstream or repairing its dependency set.

## Independent review

`scratch/google-packaging-review.md` records independent **PASS** for bounded
static packaging, installed metadata and dependency consistency, with no blocker
for that scope. Review independently verified all 101 wheel RECORD rows, pinned
source/payload identity, installed file bytes and RECORD, and the retained
107 → 109 → 110 distribution deltas (only setuptools, wheel, then workspace-mcp).
An isolated offline `uv pip check` rerun exited 0: **110 packages, all compatible**.
No build, install, application import or entrypoint was run by the reviewer.
This does not establish strict-adapter, runtime, release or cross-platform acceptance.

User approval covered **option 2 only**, the bounded upstream packaging run;
scopes remain unapproved. Any future additional install/native/live work requires
separate authorization; the recorded upstream installation itself was authorized.

## Minimal reproducible procedure — manual operator steps

**Nonblocking review caveat:** these snippets are operator-guided steps, not a
fail-closed automated acceptance runner. Pin/cleanliness, absent-build-tools
baseline and distribution-delta checks require manual enforcement; there is no
`set -e`, and the archive uses PIN even if displayed HEAD differs. A future
executable runner must enforce those guards before installation. Do not blindly
rerun against the already-prepared 110-distribution runtime. This caveat does not
invalidate the recorded run.

Requires the previously provisioned isolated runtime and its existing dependency
set; this is not a fresh-environment dependency provisioning recipe. Use one owner,
sequentially. Stop on an unexpected requirement, install delta, or failed check;
do not sync, repair, uninstall, fetch Python, or add other build tooling.
Run from the feature worktree root. All new paths must remain in this worktree.

```sh
R="$PWD/scratch/google-upstream-runtime"
D="$(mktemp -d "$PWD/scratch/google-packaging-XXXXXXXX")"
mkdir -p "$D"/{home,config,cache,tmp,source,artifacts,logs}
UV="$R/bootstrap/bin/uv"
PY="$R/venv/bin/python"
PIN=6df4ad5a9fd1209f1e946c12cdffa64226b5f694
# Inspect and record branch, full SHA, status; canonical must be clean at PIN.
git branch --show-current; git rev-parse HEAD; git status --porcelain=v1
git -C "$R/upstream" rev-parse HEAD
git -C "$R/upstream" status --porcelain=v1
clean() {
  env -i HOME="$D/home" PATH=/usr/bin:/bin XDG_CONFIG_HOME="$D/config" \
    TMPDIR="$D/tmp" UV_CACHE_DIR="$D/cache" UV_KEYRING_PROVIDER=disabled \
    UV_PYTHON_DOWNLOADS=never PYTHONDONTWRITEBYTECODE=1 "$@"
}
snapshot() {
  clean "$PY" -I -c 'import importlib.metadata as m,json; print(json.dumps(sorted([(d.metadata["Name"],d.version) for d in m.distributions()]),indent=2))'
}
snapshot > "$D/logs/distributions-before.json"
clean "$UV" --no-config -v pip install --python "$PY" \
  --no-python-downloads --keyring-provider disabled \
  --index-url https://pypi.org/simple --only-binary :all: --no-deps \
  setuptools==80.9.0 wheel==0.45.1 > "$D/logs/build-deps.txt" 2>&1
snapshot > "$D/logs/distributions-after-build-deps.json"
# Verify only these two missing build distributions were added.
git -C "$R/upstream" archive --format=tar "$PIN" > "$D/artifacts/upstream.tar"
tar -xf "$D/artifacts/upstream.tar" -C "$D/source"
# Run in the fresh export, NEVER the canonical checkout or strict-copy.
(cd "$D/source" && clean "$UV" --no-config build --wheel --python "$PY" \
  --no-python-downloads --no-build-isolation --offline --no-create-gitignore \
  --out-dir "$D/artifacts") > "$D/logs/build.txt" 2>&1
WHEEL="$D/artifacts/workspace_mcp-2.7.1-py3-none-any.whl"
```

Before installation, inspect with stdlib `zipfile` and `importlib.metadata` only:
read the member list and METADATA/entry points, compare requirements to archived
pyproject, assert the expected modules/service packages/data, flag unrecognized
namespaces and test material, check duplicate names and RECORD coverage plus every
listed digest and size. Use `importlib.metadata.PathDistribution(zipfile.Path(...))`
for archive metadata on Python 3.13; `Distribution.at(zipfile.Path(...))` raises
TypeError. Never import application modules or load/invoke entry points.
The exact inspection implementation is retained in the scratch evidence below.

```sh
# Only after static inspection passes and no unexpected requirements appear:
clean "$UV" --no-config pip install --python "$PY" --no-python-downloads \
  --offline --no-deps "$WHEEL" > "$D/logs/install.txt" 2>&1
clean "$UV" --no-config pip check --python "$PY" --offline \
  --no-python-downloads > "$D/logs/check.txt" 2>&1
snapshot > "$D/logs/distributions-after-wheel.json"
# Verify only workspace-mcp was added, and re-record Git state and clean PIN.
git branch --show-current; git rev-parse HEAD; git status --porcelain=v1
git -C "$R/upstream" rev-parse HEAD
git -C "$R/upstream" status --porcelain=v1
```

## Local evidence and provenance limits

Full commands, results, failure, hashes and artifact paths:
`scratch/google-packaging-validation.md`.
Run directory: `scratch/google-packaging-fb824f49054241338f98d808d66d1f48/`;
`inspect_wheel.py`, `commands.jsonl`, `logs/`, and `artifacts/` retain details.
Scratch is local/ignored, not a published release artifact or durable CI gate.

Produced wheel SHA-256:
`469a83fc6ac7a840d06df5b1e0be7edec7b8d438981ba39800b20389c860dda9`.
This identifies this build only; byte-for-byte rebuild determinism was not tested.
Build dependencies were installed from public PyPI using a fresh cache. Their
exact logged artifact URLs were independently re-downloaded and hashed against
public simple-index SHA-256 fragments. Those are post-install artifact hashes,
not hashes captured from uv's original transfer; no stronger transfer provenance
is claimed. No pip/build frontend was installed. Build backend execution is not
an OS sandbox; `--offline` is uv's package-network restriction, not a systemwide
network firewall. No tests, application imports, browser, credentials/keychain,
Google calls, scope approval, activation, production changes or release action
were performed in this packaging validation.
