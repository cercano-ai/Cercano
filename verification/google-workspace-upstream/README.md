# Pinned Google Workspace strict-token contract probes

These are **desired-safety assertions**, not upstream acceptance tests. Current pin
fails them: do not xfail, invert assertions, or treat baseline success as acceptance.
No production integration, credentials, consent or tool/scope configuration is added.
`contract.required` is a synthetic mock scope label, not a Google permission.

From the repository root, with the scratch runtime provisioned:

```sh
bash verification/google-workspace-upstream/run-offline.sh guard-check # EXPECT exit 97, one DNS denial
bash verification/google-workspace-upstream/run-offline.sh imports     # EXPECT exit 0
bash verification/google-workspace-upstream/run-offline.sh tests       # EXPECT exit 0; 27 baseline tests
bash verification/google-workspace-upstream/run-offline.sh contracts   # EXPECT nonzero; safety gaps
```

**Run modes sequentially only, never concurrently:** pytest uses shared
`ROOT/tmp/pytest` basetemp rather than a per-run directory. Concurrent invocations
can interfere with each other's pytest temporary files. Bounded independent
review found no blocking harness defect for the reviewed sequential use.

The wrapper checks the clean upstream pin and lock blob before launch, clears the
environment, and allocates a fresh HOME/config/cache/tmp under ignored scratch.
The runner installs its audit hook **before third-party imports**, blocks DNS,
connect/bind/sendto and process spawning, restricts file reads to runtime/harness
plus three stdlib system files and `/dev/null`, and denies writes outside runtime
or into upstream. Any denial forces exit 97 even if swallowed. `guard-check`
imports a module whose top-level DNS call must be denied before resolution.
MIME lookup and IPv6 capability probing are disabled in the harness only.
This is a bounded Python audit guard, **not an OS/native-code sandbox**. Do not use
it for arbitrary upstream suites or unreviewed native code. Never provide real
secrets. The scope/expiry probe deliberately replaces `get_user_info`, not the
provider's grant/expiry construction. Service construction and proxy storage I/O
are in-memory mocks; no actual Google services are built or contacted.

## Minimal provisioning (separate, download-only preparation)

Runtime is deliberately not committed. No entire upstream copy belongs here.
This recipe downloads public source/packages, not Google data; it is **not part
of the deny-network probe phase**. Host used: macOS arm64; bootstrap `/usr/bin/python3`
3.9.6. A different platform requires its own explicit Python artifact pin.

Pins:

- Source: `https://github.com/taylorwilsdon/google_workspace_mcp.git`, detached
  `6df4ad5a9fd1209f1e946c12cdffa64226b5f694` (2.7.1).
- `uv.lock` Git blob `0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5`, SHA-256
  `4e56338a4d89639630f9465f862c6ede42826d06a7a842c2b25a99b3ab790e06`.
- `pyproject.toml` SHA-256
  `e661927d803fa176e6c9f12a50b3254b2d27388db00b26ab06332f4bc14e2837`.
- uv 0.9.13 from public PyPI (`https://pypi.org/simple/uv/`), macOS artifact
  `uv-0.9.13-py3-none-macosx_11_0_arm64.whl` (bootstrap log records this artifact).
  The recipe makes that source explicit; original log does not record a wheel hash.
- uv-managed CPython 3.13.9, python-build-standalone **20251120**, source
  `https://github.com/astral-sh/python-build-standalone/releases/download/20251120/cpython-3.13.9%2B20251120-aarch64-apple-darwin-install_only_stripped.tar.gz`,
  SHA-256 `29d38bd5fbe267b37cecac990015c662796edcf51c2f5e321d59ec06a1850816`
  (uv 0.9.13 download registry pin; do not substitute a moving Python version).

```sh
R="$PWD/scratch/google-upstream-runtime"
mkdir -p "$R/home" "$R/config" "$R/cache" "$R/tmp" "$R/logs"
git clone --no-checkout https://github.com/taylorwilsdon/google_workspace_mcp.git "$R/upstream"
git -C "$R/upstream" checkout --detach 6df4ad5a9fd1209f1e946c12cdffa64226b5f694
/usr/bin/python3 -m venv "$R/bootstrap"
env -i HOME="$R/home" PATH=/usr/bin:/bin PIP_CACHE_DIR="$R/cache/pip" \
  "$R/bootstrap/bin/python" -m pip install --index-url https://pypi.org/simple uv==0.9.13
# uv 0.9.13 pins the above standalone artifact/checksum for this platform.
env -i HOME="$R/home" PATH=/usr/bin:/bin UV_CACHE_DIR="$R/cache/uv" \
  UV_PYTHON_INSTALL_DIR="$R/python" "$R/bootstrap/bin/uv" python install 3.13.9
# Verify source/lock hashes above; never uv lock/update or relax --frozen.
git -C "$R/upstream" rev-parse HEAD HEAD:uv.lock
shasum -a 256 "$R/upstream/uv.lock" "$R/upstream/pyproject.toml"
env -i HOME="$R/home" PATH=/usr/bin:/bin XDG_CONFIG_HOME="$R/config" \
  UV_CACHE_DIR="$R/cache/uv" UV_PYTHON_INSTALL_DIR="$R/python" \
  UV_PROJECT_ENVIRONMENT="$R/venv" "$R/bootstrap/bin/uv" sync \
  --project "$R/upstream" --frozen --no-default-groups --group test \
  --no-install-project --python 3.13.9
# After caching, repeat sync with --offline to verify reproducibility.
```

This provisioning recipe establishes source-import/test readiness only.
**Historical:** the earlier packaged-install attempt failed offline because
setuptools/wheel build requirements were not cached. That failure is superseded
only by the separately authorized **option-2** [packaging validation](packaging.md):
the unchanged upstream 2.7.1 wheel was built, offline-installed with existing
runtime dependencies, and statically verified on Darwin arm64. Independent review
passed all **101 wheel RECORD rows** and offline `uv pip check` (**110 packages,
all compatible**). Only setuptools 80.9.0, wheel 0.45.1, then workspace-mcp 2.7.1
were added; no upstream patch or dependency repair was made.
The strict adapter remains source-only: it was not packaged or exercised as an
installed-wheel runtime. Release packaging/activation and live gates remain
blocked; scopes remain unapproved. Future additional installs/native/live work
require separate authorization, not retroactive permission for this completed run.
Important lock-resolved versions: fastmcp 4.1.4, mcp 2.3.0, google-auth 2.49.2,
google-api-python-client 2.201.0, pytest 9.0.3, pytest-asyncio 1.3.0.

## Interpretation and boundary of evidence

The 14 probes cover identity-only/partial grants, unknown/expired/short expiry,
cache expiry sliding, inherited JWT delegation, invalid identity, close, raw
non-refreshable conversion/no store access, proxy refresh-credential recovery,
unvalidated raw-token expiry fallback, session-only missing scopes, and the
identity→fabricated scopes→tool authorization chain. They do not prove JWT
acceptance (the inherited verifier is a spy returning rejection), full server
reachability of every branch, or whole-system no-persistence. Proxy recovery
explicitly models populated provider/JTI/upstream stores; raw external mode
passes the no-store/non-refreshable control when those mappings are absent.
Session-only and raw fallback probes call helpers directly, not a full request.
No browser, live tokens, keychain, network, refresh or service startup is used.

**Disposition: unmodified upstream remains blocked.** Identity-only userinfo does
not attest grants or absolute expiry. Minimal auth adaptation must validate
actual grants/absolute expiry and subject/client binding, preserve immutable
expiry, reject missing metadata and session-only scope fallback, exclude inherited
JWT/proxy/refresh/raw fallbacks, and create request-scoped non-refreshable
credentials. Full lifecycle/persistence/login/replay contracts remain separate.

**Historical unchanged-upstream checkpoint: fail closed / do not integrate the
unmodified pin.** At this checkpoint no trusted host attestation, channel or
topology had been selected or implemented; this is not the current architecture
status. The subsequently selected owned-local host-metadata channel and bounded
strict adaptation are recorded in the [current implementation checkpoint](../../docs/google-workspace-integration-limitations.md#current-bounded-resourceapplication-checkpoint-2026-11-28). The
observed userinfo path cannot supply authoritative grant/expiry evidence. A
separately approved design must choose authoritative Google validation over an
explicitly allowed channel or a trusted host attestation bound to token identity,
subject, client, grants and absolute expiry with replay/session/revision controls.
Neither is silently assumed or simulated by adding arbitrary userinfo fields.
See `scratch/google-upstream-contract.md` for exact run output and source lines.
