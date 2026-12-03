# Workflow publication authorization — 2026-12-03

Bryan Costanich (release owner) confirmed enabling publication and asked Adrian
Stevens to handle publishing. `formula_set.PUBLICATION_ACCEPTED` is set to True,
which opens the `publication-preflight` gate in `release-macos.yml`: a
`publish=true` run creates the GitHub release, publishes the three-formula tap
commit and submits Chocolatey packages. Every run still needs the `release`
environment approval, and all technical checks (archive, provenance, verified
formulas, immutable assets) remain. `coordinated_publish.PUBLICATION_ACCEPTED`
(the isolated historical publisher) stays False.

This is publication authorization, not a claim that the native/runtime,
changed-source A/B or clean-Mac qualifications in the integration audit are
complete. The gate tests now force the flag off where they check closed-gate
behaviour.

Rehearsal evidence for the first release under this authorization: v0.29.0 at
`c405bee6`, run 47193643794 (publish off), all jobs passed; Linux packages
accepted (signing 31/31, Debian/Ubuntu amd64 52/52, Raspberry Pi 4 arm64 upgrade
from 0.28.2).

---

> **Historical v0.27.0 evidence only.** The authorization and recorded execution
> below apply solely to the prior standalone operation. This integration restores
> neither that authorization nor any executable enablement. Both publication
> acceptance booleans remain False. This is not current-source acceptance.

# Explicit bounded v0.27.0 publication authorization — 2026-11-15

The user explicitly instructed: **“publish it. we'll review from the live test”**,
then authorized enabling `PUBLICATION_ACCEPTED = True` for the existing coordinated
publisher and publishing exactly one coherent three-formula commit to
`cercano-ai/homebrew-cercano` main. This is publication authorization, **not** a
claim of completed human acceptance, real-model inference, changed-source A/B,
clean-machine qualification, independently repeated Apple ticket comparison, or
broader supported-platform/runtime qualification. Those qualifications remain
pending/unclaimed. Prior disabled-policy statements in historical verification
notes describe their original runs, not this revised authorization.

Scope: v0.27.0, public darwin-arm64 archive SHA-256
`18c68ccc69662da6d18b8017a3eba7eaebc67e057065b90bb66deba2838d2aa0`;
reviewed tap base `caffd060597d6ca9706c9fa4db0c7c042722d7ef`;
monolith before SHA-256
`50f68b11106b7ca865bd931a0e945fc454c4275283d9e93ade230c2f548be5be`,
both sibling formulas absent. Any other live state stops the operation except
exact already-published reconciliation under the publisher's existing checks.

All technical gates remain: genuinely downloaded public archive, exact read-only
live snapshot, existing renderer/preparer, mandatory live pinned provenance,
canonical three-file contents, exact-before/base checks, one `expectedHeadOid`
mutation, sanitized credential/diagnostic boundaries, and no uncertain retries.
No workflow/legacy publisher is enabled. No source push/merge, installed package,
VM, GitHub release, Chocolatey, credential setup or broader permissions are
within this authorization.

## Execution evidence

**Published and verified:** canonical tap commit
[`0557c9ee7725f7f83832b30359381ea7e413216c`](https://github.com/cercano-ai/homebrew-cercano/commit/0557c9ee7725f7f83832b30359381ea7e413216c),
sole parent `caffd060597d6ca9706c9fa4db0c7c042722d7ef`.

- Local feature-branch authorization checkpoint: `9f6a643bf659` (not pushed).
- Offline Python discovery: **103 tests passed**. Ruby formula suite: **5 tests,
  40 assertions passed**, no skips. `git diff --check` passed.
- Mandatory standalone live `pinned_provenance.py`: **exit 0**, CI evidence
  validated. The publisher independently ran the same mandatory live validator
  again before tap access/mutation. No cache or synthetic pins were supplied.
  Its `publication_authorized: false` means evidence itself grants no authority;
  the separate explicit user authorization above supplies that authority.
- Read-only exact live snapshot matched the expected base, monolith hash and
  2239-byte size; both siblings were absent. Public archive was genuinely
  downloaded credential-free: **45,728,133 bytes**, exact trusted SHA-256.
  Existing renderer and preparer produced the reviewed canonical three-file plan.
- Existing authenticated `gh` credential was used only after verifying current
  canonical tap write permission. Token capture stayed inside Python and was
  passed to the publisher CLI only through the child environment. No token,
  credential setup or raw transport diagnostic was printed or committed.
- Exactly **one publisher CLI invocation**, confirmed exit 0; one coherent
  `expectedHeadOid` mutation through the unchanged publisher. No retries.
- Independent post-publication GraphQL snapshot matched **all formula bytes**,
  canonical commit marker and sole expected parent. REST commit evidence verified
  exactly three changed paths: monolith modified, two siblings added; no unrelated
  file changes. All three formulas use version `0.27.0`, the same canonical public
  archive URL and trusted SHA-256 above. No installed package or VM action ran.

| Formula | Verified live content SHA-256 |
| --- | --- |
| `Formula/cercano.rb` | `2d076fc9d3a25e3fcb017e0180a17eea69d0e15686b778e5431c573ed843a741` |
| `Formula/cercano-agent.rb` | `86387592093053143e41110089888880b5d4d8e5ff5600e6174f183a2f712e16` |
| `Formula/cercano-cli.rb` | `5fd3dc1b1192336a4ea62b6202f53661cfe115080f2aad9195f072d06b7f8a0c` |

Retained sanitized evidence: [review plan](publication-20261115/plan.json),
[standalone live provenance](publication-20261115/provenance.json),
[preparation snapshot/download](publication-20261115/preparation-evidence.json),
[publication and live verification](publication-20261115/publication-evidence.json).
The preparer's historical `review-only-publication-blocked` label and formulas'
fixture/not-release-ready caveats were intentionally retained as canonical bytes;
no acceptance claim or technical check was weakened to publish. Human/real-model,
changed-source A/B, clean-machine and broader qualification remain unclaimed.
