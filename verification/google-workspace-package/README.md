# Phase 9 isolated pinned Python bundle tooling (not activation)

`bundle.py` assembles an offline directory bundle from **three explicit tar
artifacts**, without executing input code, resolving dependencies, installing
anything, accessing the network, or touching the shared prepared runtime. This
is tooling acceptance, **not a built/installed strict-runtime acceptance result**.
It deliberately does not copy a venv or select Python through PATH.

See [retained experiment-only artifact provenance](provenance.md) for the separate
interpreter/wheel evidence and remaining native/runtime gates (not activation).

## Inputs / contract

Supply a reviewed JSON lock to `build --lock /absolute/lock.json --output
/absolute/new-bundle`. Artifact paths are absolute or relative to that lock,
never discovered from the checkout. Output must not already exist. Schema:

- `schema`: `1`; `python`: `"3.13.9"` (CPython); `upstream`:
  `"6df4ad5a9fd1209f1e946c12cdffa64226b5f694"`.
- `platform`: `darwin-arm64`, `linux-x64`, or `linux-arm64`. This labels an input
  target; it does not prove native compatibility. Windows private launch is not
  supported.
- `artifacts`: exactly `runtime`, `dependencies`, `source`. Each object supplies
  `path`, whole-archive `sha256`, exact `files` mapping (relative path -> SHA-256),
  nonempty `version`, `provenance`, and `licenses` (paths within that artifact).
- `distributions`: nonempty list of dependency objects with `name`, exact
  `version`, and `licenses` paths relative to dependencies. Include all transitive
  distributions, original `.dist-info` metadata and applicable notices/licenses.
  The assembler checks presence, not legal sufficiency or dependency resolution.

`runtime` must be a **standalone relocatable distribution**, rooted directly at
`bin/python3.13`, `lib/python3.13/...`, with stdlib, native extensions, required
shared libraries and licenses. The executable and `lib/python3.13/os.py` are
mandatory sentinel files, not a dependency-closure test. Venvs, symlinks and
hardlinks are not accepted. Artifact preparation must use an explicitly audited
regular-file export; do not blindly dereference links or pretend a copied venv
is relocatable. Repackaging a distribution changes its digest: retain both the
original source artifact hash and exact export hash/procedure in provenance.

`dependencies` is an explicit offline prepared site-packages artifact with
complete pinned dependency inventory. This tool does not unpack wheels, run pip,
or synthesize dependencies. A separate reviewed preparation step must validate
wheel RECORDs, tags/ABI, dependency closure, licenses and original wheel hashes,
and retain those facts in provenance. `.pth` and bytecode are rejected rather
than executed; dependencies needing `.pth` require an explicit packaging design.
No console scripts from dependencies are used.

`source` is a separately prepared, reviewed strict-source export containing
pinned upstream modules/resources, exact strict patches, and the entire
`cercano_google_strict` package (including future broad-policy modules). Required
members include `core/tool_tiers.yaml`, `__init__.py`, `workspace_app.py`,
`private_launcher.py`, `private_admission.py`, and `upstream_strict.py` in the
adapter package. `cercano_bundle_policy.py` must be explicitly supplied and export
`POLICY` compatible with that adapter's validator. It is **trusted static Python
code**, not HTTP data or environment authority. No default/sample/release policy
is supplied by these tools. The import name is reserved: only the exact
`source/cercano_bundle_policy.py` is accepted; policy package/namespace directories,
native-module alternatives, case variants and copies elsewhere in any artifact
are rejected, even when their hashes are in the lock. This prevents the known
package-over-module ambiguity, not arbitrary import manipulation by trusted code.
Policy contents/approval and compatibility still require independent review and
validation with the real adapter; the assembler does not execute a validator.
Future broad adapters can add modules/resources to
the reviewed source inventory without changing the launcher or active sample.
The entry calls only `run_private_workspace(POLICY)`, never upstream `main` or
its OAuth/bootstrap/CLI entrypoints.

Use the pinned committed-blob/export and strict exact-patch checks described in
`upstream_prepare.py` as preparation precedents, in a separately owned location.
Do **not** run that script here: its main function writes shared strict-copy.
Record original commit/export digest, exact patch digest, adapter revision and
file digests, preparation commands and policy review status in `provenance`.
The builder validates supplied bytes against the reviewed lock; it does not
independently attest that arbitrary supplied bytes descend from the stated Git
commit. Never generate a lock from dirty input and call that provenance.

## Outputs and verification

The output contains `runtime/`, `dependencies/`, `source/`, a fixed `launch`,
`entry.py`, `bundle_verify.py`, and `bundle-manifest.json`. The manifest retains
input hashes, versions, licenses and provenance (but omits artifact locations),
and hashes every output file except itself, with exact permission modes. Build
prints its SHA-256. Retain that digest out of band with the reviewed artifact:

```text
/usr/bin/python3 -I -B verification/google-workspace-package/bundle.py build --lock /absolute/lock.json --output /absolute/new-bundle
/usr/bin/python3 -I -B verification/google-workspace-package/bundle.py verify --root /absolute/new-bundle --manifest-sha256 <retained-digest>
```

Archive validation rejects duplicate names, case aliases, traversal, absolute
paths, links, special files, privileged modes, file/directory collisions,
`.git`, bytecode (`.pyc`/`.pyo`) and `.pth` files. At every depth (case-insensitively),
`pyvenv.cfg` and `sitecustomize`/`usercustomize` modules or package directories
(including native-extension variants) are excluded, including empty directory
markers. These are deliberately conservative export restrictions even though
`-S` suppresses ordinary site startup. Policy import alternatives are also
excluded as above. Exact inventories reject dirty/extra/missing files. Installed
verification enforces these same path exclusions, even with a consistently
rewritten manifest, and rejects extra/missing/changed regular files, links,
hardlinks, special files and mode changes. Other empty directories are not
inventoried. Inputs must be immutable during assembly; this is not a hostile
concurrent-filesystem sandbox. Large archive resource limits are not implemented;
only operator-reviewed local artifacts are supported.

Absolute invocation of `/relocated/bundle/launch` uses `/bin/sh` and the bundled
interpreter directly, with `-I -S -B`. It has no PATH, cwd or checkout discovery,
no installer and no policy arguments. The Python bootstrap verifies inventory
before application imports, adds only bundle source/dependency paths, and checks
3.13.9. The trusted owner must supply a clean environment (including native
loader variables) and the established inherited private fd3/4/5 contract.
Verification **must precede launch**, using a separately trusted verifier and an
independently retained manifest digest, not merely the verifier shipped inside an
untrusted bundle. Protect the bundle and ancestor directories against writes
before verification and throughout execution. The interpreter and verifier
necessarily execute before the in-process check. The manifest is unsigned; its
self-check is not authentication, malicious-code protection, nor approval of a
policy. Replacing policy bytes and their manifest hash passes the unanchored
self-check by design; hashes establish consistency with reviewed inputs, not
interpreter, dependency or policy authenticity.
Static policy code and dependency/native loaders are trusted, not sandboxed.
Host composition/resolution, production registration and live activation are
intentionally untouched.

## Bounded JSON-only MIME bootstrap

After inventory verification and **before** adding application/dependency import
paths, the bundle entry calls `bundle_verify.initialize_mime()`: it clears
`mimetypes.knownfiles` and then calls `mimetypes.init(files=[])`. An empty `files`
argument alone still reads ambient candidates on cold CPython 3.13.9. No system
MIME read permission is required or granted. Normal pinned stdlib suffix/encoding
maps and subsequent dependency `add_type` registrations remain enabled; this is
not an empty registry or a patched FastMCP. Already initialized registries are
rejected, not silently blessed. The helper accepts POSIX Darwin/Linux only;
Windows registry initialization is unsupported. Actual isolated evidence currently
covers Darwin arm64 only, not Linux runtime acceptance.

This bounded runtime boundary is **the static five-tool JSON-only Tasks/Calendar
fixture**, not general media, attachment/upload/download, Drive content sniffing,
skills serving or Markdown resource discovery. Broader policy compatibility is
not established by successful import. OS-specific MIME overrides are deliberately
excluded. Reassess explicit manifest-covered MIME data and tests before supporting
non-JSON capabilities. Entry bootstrap is the supported bundle path; calling the
shared source factory outside it is not covered or changed by this package fix.
See `scratch/google-package-real-bundle.md` for retained before/after real-dependency
factory discovery, unchanged deny controls and independent-review boundary.

## Current missing inputs and provenance limits

Existing records identify CPython 3.13.9 on Darwin arm64 and an upstream-only
wheel build; they do not supply a reviewed portable interpreter artifact/export
lock. The local `scratch/google-upstream-runtime/python/` distribution and its
venv are **not used, copied, modified or executed by this tooling/tests**. No
claim is made about that interpreter's original transfer authenticity or
relocatability. 3.13.9 is the selected pin; suitability must be established on
an independently supplied standalone artifact.

A real build still requires:

1. A standalone CPython 3.13.9 regular-file tar, exact artifact/file hashes,
   source-distribution provenance, native-library inventory and licenses.
2. A matching complete dependency tar, exact artifact/file hashes and reviewed
   per-distribution versions, wheel provenance, licenses and ABI/closure proof.
3. A final reviewed strict adapted-source tar and exact artifact/file hashes,
   patch/source lineage, resources/licenses, plus an explicitly selected static
   policy module. There is no release-approved broad policy in this tooling.
4. The reviewed lock tying these three artifacts to the target platform, plus
   an independently retained final manifest digest and trusted verifier.

**Remaining real-input gate:** none of the synthetic results below admits the
existing extracted runtime or venv as a portable input. Supply original CPython
archive provenance/hash and authenticated origin, an audited regular-file export
with stdlib/native-library/license inventory and relocation design; complete
original dependency artifacts with wheel hashes, RECORD/tag/ABI/closure review;
and exact reviewed upstream/strict patches, resources and an adapter-validated,
explicitly approved fixed policy. A fresh hash of an extracted install cannot
recover missing original-transfer authenticity. Reviewed exports must exclude
all nested venv/startup artifacts and undergo broader import-shadowing review;
these filename checks are not a general audit of Python imports. Only after
those inputs and the lock are reviewed may a real offline build be attempted;
it still does not pass the installed/runtime acceptance gate below.

Nothing is fetched to fill these gaps. Historical unchanged-upstream wheel
acceptance is not reused as strict bundle acceptance.

## Tests and remaining installed proof

Run synthetic tests using the system stdlib only:

```sh
/usr/bin/python3 -I -B -c 'import sys,unittest; sys.path.insert(0,"verification/google-workspace-package"); r=unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.discover("verification/google-workspace-package",pattern="test_bundle.py")); sys.exit(not r.wasSuccessful())'
```

Each test gets a separate auto-cleaned `synthetic-*` scratch directory under this
tooling directory, never the shared prepared runtime. Nineteen tests exercise cold
MIME initialization/warm-state rejection, bootstrap order, build,
external digest verification, relocation after deleting original inputs,
corruption/missing/extra/mode failures, dirty inventories, missing artifacts,
pin/policy rejection, no-overwrite, links, archive attacks and duplicate JSON.
Regressions cover fully inventoried policy package/native/case/cross-artifact
alternatives, nested venv/startup artifacts in all three roles, installed path
exclusions despite manifest rewrites, non-executing fixed-policy origin discovery,
and the intentional distinction between an unanchored self-check and authentication.
Fake interpreter and policy/application bytes are **never executed**. Relocation here proves inventory
independence only, not Python/native/application relocation.

After broad adapter implementation and real artifact preparation, independently
verify exact installed bytes and license inventory, relocate outside checkout,
remove access to build inputs, run with clean environment/unrelated cwd and prove
native interpreter/extension loading and dependency closure. Then exercise actual
private descriptors, readiness/discovery, resource loading, synthetic representative
cross-service reads/writes, policy/grant/identity denials, cancellation, owner EOF,
shutdown and no credential/bootstrap paths. Re-run on each claimed native target.
The bounded installed-host checkpoints below cover selected parts of this gate,
not a distributable install. Full artifact provenance, broader host/lifecycle
coverage, independent security/release review and live/native acceptance remain
pending. No Phase 9 completion or activation claim.

## Exact-input archive / wheel inspection (separate from assembly)

`inspect_inputs.py` statically validates the pinned 89-wheel experiment manifest,
original hashes, archive safety, wheel RECORD/METADATA/tags, dependency/extras
closure and runtime export policy. It imports the **host** pip-vendored
`packaging` parser; it neither installs dependencies nor imports input code.
Supply `--manifest`, `--originals` and a **new** `--output` directory. Default is
inventory only; `--export` writes regular-file runtime/dependency trees only after
all static checks pass. The manifest SHA-256 is pinned in code. This is not a
generic wheel installer or a source artifact builder. Unsupported schemes and
startup artifacts fail closed; runtime exclusions and materialized safe aliases
are recorded, not silently treated as an unchanged archive.

Run all local tests with host Python:

```sh
/opt/homebrew/bin/python3 -I -B -m unittest discover \
  -s verification/google-workspace-package -p 'test_*.py' -v
```

The real-input report is `scratch/google-package-real-input-validation.md`.
Static inputs/export passed. Independent inspector rereview reproduced 38 passing
package tests and the exact-input static audit after unsupported metadata,
duplicate Requires-Python, and excluded-alias regressions were corrected
(`scratch/google-package-inspector-rereview.md`).

The earlier sandbox startup failure is superseded by the bounded independent
runtime-isolation review (`scratch/google-package-runtime-isolation-review.md`):
a literal root-directory read allowance fixed the system control without a
recursive read allowance. Credential-shaped read, write, and network denial
controls passed before execution. Python 3.13.9, selected native standard-library
imports, actual rename-based relocation, and unchanged runtime inventories passed.
This does **not** establish native-wheel/dependency loading, application or bundle
acceptance, general hostile-code isolation, or distribution readiness. Root
project 2.7.1 versus editable lock 2.4.2 remains deliberately unresolved.

## Maintained opt-in private-host acceptance

See [private-host-acceptance.md](private-host-acceptance.md) for the corrected
trusted-fixture descriptor gate, explicit anchored evidence invocation, exact
dependencies, historical failed revocation predicate, and shell versus synthetic
direct-mode limits. This does not activate a product or supersede provenance and
release gates. Actual promotion runs are recorded in
`scratch/google-package-private-host-promotion.md`.

The separate [reviewed installed16 fixture](private-host-acceptance.md#installed16-reviewed-offline-fixture)
at `866be5dfcde8` passed normal and race on Darwin/arm64: shell verifies the
unchanged launcher and exact catalog, while direct dispatches the sixteen
literal cases through synthetic final HTTPS. The explicit test snapshot
`source5b50eaccb8c2` does not replace the `original5` default or satisfy the
portable-installation or release gates above.

The separate [reviewed installed17 fixture](../../docs/google-workspace-offline-verification.md#installed17-drive-package-checkpoint)
at `02bdd4a82755` uses explicit snapshot `sourcee811fce9c1e4` and records
independent normal and race passes. Shell checks the exact 17-name catalog and
owned cleanup without dispatch. Direct exercises synthetic final HTTPS for
Drive GET/PATCH, GET 401 without PATCH, and ambiguous PATCH without replay.
Without `drive.file`, both modes reject initialization under the immutable
policy, not a per-tool denial. This does not rerun the sixteen literal cases,
cover Sheets add or live HTTPS, change the `original5` default, or establish
release readiness.
