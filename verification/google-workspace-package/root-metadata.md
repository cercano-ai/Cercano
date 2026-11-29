# LOCAL root metadata consistency — 2026-11-29

## Scope and disposition

The local `workspace-mcp` project declares **2.7.1**, while the lock's unique
editable root (`source = { editable = "." }`) records **2.4.2**. Within the
root dependency metadata tested here, this is a **version-only discrepancy**:
18 base requirements, 25 optional requirements across seven extras, five
dependency groups, and six uv constraints agree exactly after representation
normalization. Python requirements agree at `>=3.11`.

**Preserve both originals. Do not rewrite, relabel, regenerate, or install the
root as though these versions matched.** This is evidence for a separate
packaging inventory recording both versions, not authorization to accept an
upstream frozen install. Source/export identity and any eventual root artifact
must be reviewed separately before packaging acceptance.

Inputs are `scratch/google-upstream-runtime/upstream/{pyproject.toml,uv.lock}`
relative to the repository root. The earlier audit is
`scratch/google-package-root-consistency.md`; the implementation also reads the
actual TOML files, rather than trusting the audit's conclusions.

## Reproduction and observed result

Run from the repository root using a **host** Python with stdlib `tomllib`
(Python 3.11 or newer):

```sh
/opt/homebrew/bin/python3 -I -S -B verification/google-workspace-package/test_root_metadata.py -v
```

Executed locally with Homebrew host CPython **3.14.6**, executable
`/opt/homebrew/bin/python3`: **7 tests passed**. `-I -S` isolates imports and
excludes site packages; `-B` suppresses bytecode writes. The default
`/usr/bin/python3` lacks `tomllib` here; nothing was installed to remedy that.
No third-party imports, prepared interpreter/venv, network, resolver, installer,
build, upstream application execution, or commit was used. Fixtures are in
memory. Only the two tooling/report files were written by this task; the
original source and lock remain unchanged and their byte pins pass.

## Local byte pins

| Original | Bytes | SHA-256 |
| --- | ---: | --- |
| `pyproject.toml` | 4,585 | `e661927d803fa176e6c9f12a50b3254b2d27388db00b26ab06332f4bc14e2837` |
| `uv.lock` | 338,260 | `4e56338a4d89639630f9465f862c6ede42826d06a7a842c2b25a99b3ab790e06` |

These identify local bytes, **not authenticity or independent upstream lineage**.
The prior acquisition review attributes commit
`6df4ad5a9fd1209f1e946c12cdffa64226b5f694`; this task did not independently
verify that attribution or contact upstream.

Recorded base candidate pins from the prior audit/local lock (not a selected
or validated closure):

| Distribution | Lock version |
| --- | --- |
| fastapi | 0.135.3 |
| fastmcp | 4.1.4 |
| google-api-python-client | 2.201.0 |
| google-auth-httplib2 | 0.3.1 |
| google-auth-oauthlib | 1.3.1 |
| httpx | 0.28.1 |
| urllib3 | 2.8.0 |
| py-key-value-aio | 0.4.4 |
| pyjwt | 2.15.1 |
| python-dotenv | 1.2.2 |
| pyyaml | 6.0.3 |
| cryptography | 50.0.0 |
| defusedxml | 0.7.1 |
| email-validator | 2.3.0 |
| pypdf | 6.21.4 |
| pytz | 2026.1.post1 |
| tzdata | 2026.3 |
| markdown-it-py | 4.0.0 |

The tests pin input bytes and compare root declarations; they do not evaluate
candidate versions against specifiers or assert candidate/artifact suitability.

## Comparison contract

`test_root_metadata.py` uses `tomllib`, `unittest`, and other stdlib modules.
Requirements become `(normalized name, requested extras, literal specifier,
literal marker)` tuples. Counters retain duplicate multiplicity and ignore
array order. Names are lowercased and separator runs normalized to `-` within
the accepted lexical subset. Requested extras are distinct from selection
markers: e.g. `[filetree]` becomes a requested extra, while the `disk` optional
requirement receives exactly `extra == 'disk'` for lock metadata comparison.
Base entries are also compared separately from optional entries.

The parser deliberately accepts only the observed compact forms:
`name>=numeric.version`, `name[one-extra]>=numeric.version`, a numeric
`.postN` suffix, and an optional literal `,<numeric.version` upper bound.
Specifier order/text is preserved, including `>=0.15.22,<0.16`. Lock requirement
records accept only `name`, `specifier`, optional single-element `extras`, and
optional literal single-quoted `extra == 'name'` markers. Root graph edges
accept only `name` and optional single-element `extra`.

This is **not a general PEP 508 parser or marker evaluator**. Unsupported forms
fail closed: URLs, arbitrary marker expressions, double-quoted markers,
multiple requested extras, wildcards, prereleases, other operators, extra
specifier clauses, whitespace variants, unknown record fields, and group
include directives. Supporting a future syntax change requires explicit review,
not silent fallback. Valid PEP syntax outside this subset may be rejected.

The checker verifies:

- Unique root, editable source, explicit expected version discrepancy and Python requirement.
- All base and optional `metadata.requires-dist` records, including extra markers,
  requested extras, specifiers, duplicates, and exact provided-extra membership.
- Base/optional/group edge names and requested extras independently of specifiers.
- Exact group keys and `metadata.requires-dev` requirements for `disk`, `valkey`,
  `test`, `release`, and `dev`; groups are not implicit runtime dependencies.
- Project uv constraints versus lock manifest: `mcp>=2.2.0`, `pyasn1>=0.6.4`,
  `oauthlib>=4.0.0`, `opentelemetry-api>=1.45.2`, `authlib>=1.9.1`,
  `dnspython>=2.9.2`. Constraints are not evidence of reachability.

Regression fixtures cover changed base/group/constraint specifiers, wrong
optional markers/requested extras, duplicate records/extras, missing edges/group
keys, duplicate roots, source/Python/version changes, unsupported syntax, and
order-independent equality. They do not mutate the originals.

## Explicit non-claims

**No whole frozen-lock consistency or transitive-closure assertion is made.**
Reading/hash-pinning the complete lock is not semantic validation of its graph.
No target marker evaluation, dependency traversal, version satisfaction,
wheel-tag/ABI/deployment selection, artifact hash verification, provenance,
license completeness, native loading, relocatability, adapter sufficiency, or
runtime acceptance follows. Descriptions, scripts, classifiers and build-system
metadata are outside the root dependency comparison. Any later closure or
acquisition step needs separate scope and review; this tooling grants neither.
