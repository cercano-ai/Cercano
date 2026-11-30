# Retained artifact provenance — isolated experiment only

This records the completed provenance/acquisition review, **not a new acceptance
or execution grant**. The [final review](../../scratch/google-package-provenance-final-review.md)
reports the experiment-only interpreter provenance and exact-wheel acquisition
gate passed; assembly, installation, strict runtime, production and release
activation are not accepted by this document. No live Google access, default
activation, extraction or downloaded-code execution is authorized here.

## Scope and exact inputs

The [accepted trust scope](../../scratch/google-package-experiment-trust-acceptance.md)
permits only the exact Astral main/self-hosted build after cryptographic and
identity verification, and the 89 exact pinned wheels via PyPI index provenance
without per-wheel publisher attestations. It does not waive verification or
permit replacements, mirrors, sdists or interpreter digest-only verification.
The acceptance record's blocked release outcome is historical; the later
standard release-specific verification below resolved that identity-profile
blocker without treating an Actions certificate policy as a release policy.

The [acquisition manifest](../../scratch/google-package-acquisition-current-20261129/manifest.json)
has SHA-256 `f2d2c41ecb32c57bbd4da0598e0e51df10a77fddddea0639902519db61cc3b3f`.
Its draft/blocked status fields predate the later verification; preserve that
history rather than rewriting it. [Original artifacts](../../scratch/google-package-original-artifacts-20261129-n9pqtr3d/)
contain regular-GIL Darwin arm64 CPython 3.13.9:

- `cpython-3.13.9+20251120-aarch64-apple-darwin-install_only_stripped.tar.gz`
- 16,962,215 bytes; SHA-256 `29d38bd5fbe267b37cecac990015c662796edcf51c2f5e321d59ec06a1850816`.

## Two separately authenticated bindings

**Build: 28/28 retained checks passed.** The [command record](../../scratch/google-package-provenance-resumed-f3ydp4gt/build.command.json)
records `gh attestation verify` exit 0 with exact repository, SLSA v1, SAN,
Actions issuer, source digest and ref constraints. [Checks](../../scratch/google-package-provenance-resumed-f3ydp4gt/predicate-checks.json)
and their [checker](../../scratch/google-package-provenance-predicate-check.py)
read the authenticated `verificationResult` in [build output](../../scratch/google-package-provenance-resumed-f3ydp4gt/build.stdout):

- `astral-sh/python-build-standalone`; repository ID `162334160`, owner ID
  `115962839`, owner URI `https://github.com/astral-sh`.
- `.github/workflows/release.yml@refs/heads/main`; issuer
  `https://token.actions.githubusercontent.com`; source/config/signer digest
  `4012f5bc3a4be4535c71740e47fd35279a8143b0`.
- `workflow_dispatch`, self-hosted runner, run `19546332463/attempts/2`, exact
  workflow/builder and resolved git dependency.
- Pre-release subject `cpython-3.13.9-aarch64-apple-darwin-install_only_stripped-20251119T1622.tar.gz`
  binds the measured SHA-256. Rekor verified timestamp:
  `2025-11-20T10:11:22-08:00`. This alone does not establish final release placement.

**Release: 25/25 retained checks passed.** The separate [command record](../../scratch/google-package-release-authenticated-20261129/asset.command.json)
records standard `gh release verify-asset 20251120 <exact retained archive>
--repo astral-sh/python-build-standalone --format json`, exit 0.
[Checks](../../scratch/google-package-release-authenticated-20261129/checks.json),
[checker](../../scratch/google-package-release-authenticated-check.py) and
[authenticated output](../../scratch/google-package-release-authenticated-20261129/asset.stdout)
retain:

- Anchored SAN `https://dotcom.releases.github.com`, Statement v1, release/v0.2.
- All seven signed predicate fields: repository `astral-sh/python-build-standalone`,
  repositoryId/packageId `162334160`, ownerId `115962839`, tag `20251120`,
  databaseId `264074870`, purl `pkg:github/astral-sh/python-build-standalone@20251120`.
- Exactly one matching release-ref subject with that purl and SHA-1
  `4012f5bc3a4be4535c71740e47fd35279a8143b0`, and exactly one exact final asset
  subject with the measured SHA-256 above.
- Authenticated `TimestampAuthority` evidence from `timestamp.githubapp.com`
  at `2026-09-24T19:59:04Z`: **not proof of signing at 2025 publication time**.

The release bundle has **zero `tlogEntries`**: TSA evidence is not release
transparency inclusion, and build Rekor evidence cannot supply release-log proof.
The applicable standard GitHub verifier requires a signed timestamp, not the
separate public-good transparency configuration; see retained matching-version
[release policy source](../../scratch/google-package-release-profile-20261129/shared-attestation-source.stdout)
and [Sigstore source](../../scratch/google-package-release-profile-20261129/sigstore-source.stdout).
The [draft policy](../../scratch/google-package-acquisition-current-20261129/verification-policy.json)
remains `DRAFT_NOT_APPROVED_NOT_EXECUTED`; its time/log and transparency wording
is qualified by the approved verifier policy. No new mandatory release-tlog
condition, or waiver of an applicable condition, is introduced here.

Cryptographic conclusions rely on retained successful installed-`gh` results,
not a new independent DSSE/certificate/TUF/TSA implementation. Retained
[verifier identity](../../scratch/google-package-release-authenticated-20261129/verifier.json)
is gh 2.92.0, SHA-256 `582a40676acf1394fcaf1c8c8bc5bad21806bd8c864b209d37b185c2df45dc92`.
No custom-root override appears in either successful command.
[Build root lineage](../../scratch/google-package-provenance-resumed-f3ydp4gt/root-lineage-final.json)
retains gh-managed TUF evidence, but exact release-invocation root target bytes,
complete TUF traffic/redirects and intermediate rotations were not exported;
installation authenticity and binary implementation remain unaudited. The older
release bundle's matching statement is not independent verification of its
particular signature. API lookup/filtering and initiator metadata are not signed predicates.

## Wheels and unresolved packaging/runtime work

All **89 wheels / 36,490,553 bytes** match retained filenames, sizes and SHA-256,
PyPI release metadata exact filename/URL/size/hash/non-yanked entries, pinned lock
wheel URL/size/hash and acquisition records. The lock matches the manifest input
hash. These are **index/lock/acquisition consistency checks, not publisher
attestations or a fresh independent TLS transfer audit**. Retained
[PyPI metadata](../../scratch/google-package-acquisition-current-20261129/metadata/)
and [pinned lock](../../scratch/google-upstream-runtime/upstream/uv.lock)
provide the comparison inputs. Acquisition records include signed CDN query
URLs; redact query values in shareable exports, rather than copying them here.

Preserve root project **2.7.1** versus editable lock **2.4.2**: an explicit
packaging-consistency disposition is still needed; no silent relabeling or lock
regeneration, and no frozen-lock consistency claim. Archive safety/export plans,
wheel contents/METADATA/RECORD, licenses, native Mach-O architecture/deployment
floors and linked libraries, complete dependency closure, reviewed strict-source
exports and assembly lock remain separate gates. Native loading, relocation,
isolated installation, adapter/private-descriptor/application behavior and
strict-runtime validation remain pending. No general macOS support floor or
live/default/release approval follows from provenance.

Documentation verification independently inspected the cited retained evidence
and read-only rehashed the interpreter and all wheels, compared retained PyPI,
lock and acquisition entries, and checked the 28/25 retained check counts and
subject hashes. Relative links were checked locally. No network, shared runtime,
package tests, artifact extraction/execution, new cryptographic verification or
commit was performed for this documentation change.
