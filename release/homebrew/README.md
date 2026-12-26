# Homebrew split package definitions

Operators: follow the authoritative [release runbook](../../docs/releases.md).
**Before tagging/dispatching:** integrated `publish=true` can upload GitHub
assets, then fail the disabled tap updater and skip Chocolatey. Tap-only
recovery is disabled too; this is not an operational full-release pipeline.

## Published status and installation

The v0.27.0 split was published to the official `cercano-ai/cercano` tap in
[commit `0557c9e`](https://github.com/cercano-ai/homebrew-cercano/commit/0557c9ee7725f7f83832b30359381ea7e413216c).
Use `brew install cercano-ai/cercano/cercano`, then `cercano-cli`.
See the [macOS installation guide](../../docs/installation-macos.md) for component
installs, upgrades and existing-monolith precautions.

**Publication is not native acceptance.** These source definitions and the
bounded workflow guards below do not establish full runtime or migration
readiness. The formula caveats tell users what they install and point to the
macOS installation guide. A caveat change also changes the canonical formula
bytes, so the live tap must be re-rendered from the new templates before the
next publication, or the tap update refuses the existing set as tampered.

| Formula | Commands installed | Package dependencies |
| --- | --- | --- |
| `cercano-agent` | `bin/cercano` | none (no CLI dependency) |
| `cercano-cli` | `bin/cercano-cli` | none (remote agent remains possible) |
| `cercano` | none | `cercano-agent`, `cercano-cli` |

All three use the same coordinated, verified darwin-arm64 archive and version.
The component installs select only their binary. The archive currently contains
those two executables, LICENSE, README.txt and runtime-inventory.json; it has
**no bundled llama/full model runtime**. No additional runtime resources are
invented or installed. The inventory describes the combined archive, not a
complete installed agent runtime, so it is not copied into either component.
Homebrew manages acquisition, checksums, Cellar, links, upgrades and removal.
There are no service/post-install/restart hooks, custom updater or user-state
operations. Bare dependencies deliberately do not promise exact-version or
atomic upgrades: partial upgrades and repository lag require native testing.

## Offline tests and rendering

From the repository root:

```sh
python3 -m unittest discover -s release/homebrew -p 'test_*.py'
ruby release/homebrew/test_formula.rb
```

Use a local coordinated archive with the exact release layout/name and its
independently trusted lowercase SHA-256:

```sh
mkdir -p /tmp/cercano-formulas
python3 release/homebrew/render_formula.py --version 1.2.3 \
  --archive /path/to/cercano-1.2.3-darwin-arm64.tar.gz \
  --sha256 "$TRUSTED_SHA256" --output /tmp/cercano-formulas/cercano.rb
```

The existing `--output .../cercano.rb` entry point and returned path are retained;
it now also creates sibling `cercano-agent.rb` and `cercano-cli.rb`. A custom
`--template` must have matching sibling component templates. All inputs/templates
are validated before writing. Existing outputs (including dangling symlinks)
are refused; exclusive creation does not clobber files arriving after preflight.
Use a private output directory controlled by the caller, with no untrusted
concurrent writers. On write failure, rollback compares device/inode identity
against retained open descriptors, skips missing or replaced paths, and attempts
all independent owned outputs even if one cleanup fails. Cleanup errors are
reported alongside the original write failure. This bounded check is not hostile
concurrency safety: checking identity and unlinking are not atomic, and in-place
modification of the same inode is not detected. This is not a crash-atomic
multi-file transaction: after a hard interruption discard the entire private
output directory and rerender into a fresh directory. Never treat an incomplete
directory as a releasable set.
Hash, strict tar layout and inventory checks remain mandatory; signatures,
notarization, architecture and binary-reported version are not verified here.

## Coordinated offline promotion preparation

After rendering, use a **private local snapshot** of the tap (with a `Formula/`
directory), not the installed Homebrew tap. No fetch or clone is performed:

```sh
python3 release/homebrew/prepare_promotion.py --version 1.2.3 \
  --archive /path/to/cercano-1.2.3-darwin-arm64.tar.gz \
  --sha256 "$TRUSTED_SHA256" --formulas /tmp/cercano-formulas \
  --tap /path/to/private-tap-snapshot --tap-base-sha "$REVIEWED_TAP_COMMIT"
```

Stdout is a review-only JSON plan containing **exactly three** paths, trusted
canonical formula contents, before/after byte hashes and update/no-op decisions.
Capture it in a new private evidence file if wanted; the tool itself writes
nothing. Inputs are strictly UTF-8 decoded without newline normalization; CRLF siblings
are not canonical. Refusals emit fixed bounded diagnostics (exit 1 for input
validation, exit 2 for CLI usage errors), never raw paths or archive errors.
All siblings must match the repository templates exactly (no legacy-owner
exception); the archive must pass checksum, layout and inventory validation.
Every existing formula is checked for downgrade and same-version checksum/text
drift. A missing component is an addition, not permission to omit it. Symlink
formula inputs/targets are refused. Use caller-controlled directories without
concurrent writers; this is not a hostile-filesystem snapshot or a Git base lock.
The optional full lowercase `--tap-base-sha` records the caller-supplied snapshot
commit in the plan (null when omitted); it does not authenticate the snapshot.
Keep the pinned read-only API tree/blob evidence alongside it. The before hashes
and base SHA are review evidence, not authorization to apply a stale plan.
Unrelated tap files are never changed. Ruby DSL tests remain a separate check.

Preparation stops **before tap mutation**. The isolated `coordinated_publish.py`
now has a bounded `--plan` CLI, but `PUBLICATION_ACCEPTED = False` still blocks it
before opening the plan, reading credentials or making API reads. There is no CLI
acceptance override or workflow integration; this does not authorize publication.
Its fake-API tests exercise one coordinated three-file commit with
`expectedHeadOid`, stale advance/rewind and races, counterfeit legacy refusal
and sanitized diagnostics; sequential Contents API writes and force updates are
not used.

In addition to absent or exact canonical split before sets, the disabled publisher
recognizes only the exact reviewed historical transition: base
`caffd060597d6ca9706c9fa4db0c7c042722d7ef`, monolith formula SHA-256
`50f68b11106b7ca865bd931a0e945fc454c4275283d9e93ade230c2f548be5be`
(2239 bytes), both component formulas absent, destination `0.27.0`, archive SHA-256
`18c68ccc69662da6d18b8017a3eba7eaebc67e057065b90bb66deba2838d2aa0`.
An arbitrary monolith-shaped preparation plan remains ineligible, even with the
test-local gate enabled. Plans cannot broaden this exact transition. Public
asset/provenance integration and release acceptance remain gates, not outcomes
of these offline tests. Even all-no-op plans prove neither published assets,
native behavior nor distribution trust.
Historical candidate repro attribution is recorded in the
[verification notes](promotion-preparation-verification.md#historical-candidate-evidence-attribution),
not an external-checkout-dependent current test.

## Coordinated publication mechanics (acceptance gate remains closed)

`formula_set.py:PUBLICATION_ACCEPTED = False` is the effective code gate for
both entry points and the `publish_set` mutation boundary, before files, credentials
or network access. It has no CLI or environment override. Runtime/native
acceptance is incomplete; do not dispatch publication-enabled release or recovery
workflows. Enabling it requires reviewed acceptance evidence,
not merely removal of a guard. Publication-enabled main workflow runs execute the
shared acceptance check in a required preflight job before any platform builds,
signing, or public release action. With the gate closed they cannot publish the
six release assets before failing at the tap. `publish=false` skips only that
publication check, so a non-publishing build/signing rehearsal remains possible.
The updater retains its own gate, including for recovery.

Both workflows pass `--formula-dir dist`, requiring the complete reviewed set.
The updater checks all three against trusted templates and a shared version,
archive and digest, validates the local archive layout/inventory, then verifies
the public archive and checksum sidecar. Old single-formula review artifacts are
not eligible for split publication (including recovery).

The Git Data API builds one tree based on the current tree and one commit with
that head as parent, then advances `main` once with `force: false`. Unrelated
paths are preserved. An exact complete set is a no-op; downgrades, same-version
mutations, mixed/tampered or incomplete split sets fail closed. Explicit ref
contention permits at most three fresh snapshots and validations. After an
ambiguous ref response, an exact reread reconciles success; other network/auth
failures stop without blind retries. Unreachable objects from failed attempts
are not publication. This is single-commit tap visibility, **not atomic Homebrew
installation/upgrade of three packages**.

Local `promote_to_tap.py cercano.rb TAP --version X.Y.Z --archive ARCHIVE`
uses the same checks (no offline bypass). After acceptance it prepares a single
unreferenced review commit with a private Git index, preserving the user's real
index, staged/unstaged/untracked files and all refs. Inspect `git show COMMIT`;
only a separately deliberate non-force/fast-forward publication may expose it.
If interrupted, existing checkout/refs stay intact; rerun preparation. Temporary
index or unreachable Git objects may remain. Never describe three filesystem
writes as crash-atomic publication.

### Supported historical monolith: explicit manual migration

An older single `cercano` formula owning both commands is a supported source tap
state; a lone split convenience definition is not. Same-version conversion is
refused: use a new coordinated release version. Users of the old monolith must
explicitly migrate, rather than running a dependency-first `brew upgrade cercano`:
record current configuration and package versions, drain/stop their old agent
when ready, explicitly unlink the old `cercano` keg, then install the two component
formulas and upgrade/install the dependency-only convenience formula. Verify
command ownership before explicitly starting the desired agent. On failure,
inspect installed/link state; unlink only the new component command links before
explicitly relinking the preserved old keg. Do not delete user data or the old
keg during recovery. Rehearse these steps in the isolated native fixture before
publication. There are no automatic unlink, restart or migration hooks. This
manual policy is settled; the remaining task is native evidence, not policy choice.

The accepted rehearsal boundary is Cercano-only updates with external runtime
paths unchanged; this does not claim ownership or retention of external llama
installations/models. Record runtime/retention and rollback evidence within that
boundary before enabling the gate.

The one-time manual migration policy is approved. Recorded native packaging
evidence now covers the historical 0.25.2 to split 0.27.0 fixture transition,
including a successful ordinary dependency-first upgrade (not an observed
ordinary-upgrade conflict). See the [bounded case outcomes](../../efforts/homebrew-native-migration-20261115/FAILURE-CASES.md)
for exact records, independent component operations, partial-set/repository-lag
recovery, uninstall preservation and limitations. These are packaging/topology
and sampled preservation evidence, not live continuity or runtime acceptance.
Keep installed-user applicability, migration/failure recovery, human acceptance and
final signing/notarization gates pending. See the [closeout handoff](../../efforts/macos-native-validation-closeout/human-acceptance.md).
Its same-source synthetic native rehearsal is real bounded evidence, **not**
changed-source or real-runtime acceptance. The accepted support boundary is
Cercano-only upgrades with external llama executable, libraries, backends,
resources and models unchanged for all dependent sessions, including idle time
and later launches/restarts. No broader external-runtime cleanup guarantee is
claimed, and this preparation does not drop existing supported platforms.

## Native fixture recipe — fresh-fixture instructions

Use a **fresh disposable macOS arm64 machine with an isolated Homebrew prefix and
HOME**, never the developer's host brew/agent/state. The recorded bounded
rehearsals above are not permission to rerun their stateful fixtures. No VM
activity is part of this documentation correction. Prepare a local tap and local
artifact; do not fetch production assets.

1. Render as above into a fresh directory. For install smoke testing, use binaries
   built locally for that disposable system. Keep the original archive/hash and
   rendered definitions as evidence. A tiny inert archive suffices only for layout
   and ownership checks, not `brew test` or runtime acceptance.
2. On that disposable machine create a local tap:
   `mkdir -p /tmp/cercano-native-tap/Formula; git -C /tmp/cercano-native-tap init`.
   Copy **all three** rendered `.rb` files into its `Formula/` directory. In this
   fixture copy only, change each `url` to the same absolute
   `file:///path/to/cercano-1.2.3-darwin-arm64.tar.gz`; retain its exact checksum.
3. Set `HOMEBREW_NO_AUTO_UPDATE=1` and `HOMEBREW_NO_INSTALL_FROM_API=1`.
   Run `brew tap fixture/cercano /tmp/cercano-native-tap`, then
   `brew install --formula fixture/cercano/cercano-cli`.
   Check `brew list --formula` has no agent and
   `brew list fixture/cercano/cercano-cli` owns only `bin/cercano-cli`
   (apart from Homebrew metadata/license bookkeeping). Run `brew test
   fixture/cercano/cercano-cli`; remote-only connectivity needs a separately
   isolated fixture agent, not the developer's agent.
4. Uninstall CLI, install `fixture/cercano/cercano-agent`, confirm no CLI was
   pulled in and only `bin/cercano` is owned; run its version-only `brew test`.
   Install `fixture/cercano/cercano`, verify both dependencies and confirm its
   own keg has no commands. Inspect `command -v cercano` and `cercano-cli` and
   `brew list` for exclusive ownership. No installation should start an agent.
5. Prepare locally built A/B sets in the same tap. Test `brew upgrade` of each
   component independently and the convenience package, including a tap missing
   B for one dependency. Record installed versions separately from running
   versions; dependency resolution is not activation evidence. Verify uninstall
   preserves fixture configuration/conversations/credentials.

## Explicit one-time old-monolith migration — manual rehearsal policy

**Approved policy with bounded recorded packaging evidence, not yet a supported
migration or live continuity claim.**
No formula hook performs migration. Never automatically unlink, overwrite,
remove a keg, kill a process, or mutate configuration/credentials. Do not use
`brew link --overwrite`, `brew uninstall --force` or destructive cleanup.
These steps are for a separately authorized **disposable macOS arm64 fixture**
with isolated Homebrew prefix/HOME/state, not commands to run on the host.

1. Historical distribution is established by the prior read-only API audit:
   the official `cercano-ai/homebrew-cercano` tap distributes the v0.25.2
   monolith, and the personal tap distributes v0.20.3. This is not evidence
   that a particular user installed either version. Record installed-user
   applicability, exact formula/archive/source identity, architecture and restart
   hooks before rehearsal. An invented monolith tests ownership only; it cannot
   substitute for the applicable historical installation.
2. Install the historical local fixture monolith in the disposable tap before
   staging the new definitions. Record `brew list --versions`,
   `brew list fixture/cercano/cercano`, canonical command targets and hashes,
   synthetic state/credential markers and any owned running processes. Save
   original formula/archive and an isolated machine snapshot for rollback.
   Establish the effective persistent `HOMEBREW_NO_CLEANUP_FORMULAE` policy
   retaining **both `cercano` and `cercano-agent`**, preserving other exclusions,
   and capture `brew config` in the actual invocation context. Disable automatic
   cleanup during the migration rehearsal (`HOMEBREW_NO_INSTALL_CLEANUP=1`).
   Do not extend any policy to other users or the developer host.
3. Drain/finish fixture conversations through supported lifecycle operations
   before manual migration. Do not kill hosts/workers or assume an old monolith
   has prepared/admitted generation state. Unprepared state must explicitly
   refuse/defer where required; never fabricate admission or silently migrate
   user data. Snapshot again after the drain. No active-session continuity claim
   is made for this one-time topology transition.
4. Stage all three locally rendered fixture formulas together in the local tap,
   using local artifact URLs as above. Confirm old ownership is actually both
   `bin/cercano` and `bin/cercano-cli`, no unrelated owner exists, and both new
   components are absent. If any precondition differs, **stop and diagnose**.
   Operator explicitly runs `brew unlink fixture/cercano/cercano` once. This
   retains the old keg; record its canonical executable/hash after unlink.
5. Operator runs `brew install --formula fixture/cercano/cercano-agent`, then
   `brew install --formula fixture/cercano/cercano-cli`, stopping on **any**
   failure. Inspect exclusive ownership and resolved paths after each step.
   Only after both succeed, run `brew upgrade --formula fixture/cercano/cercano`
   to replace the monolith definition with the dependency-only convenience keg.
   Run both component `brew test` checks and inspect versions/ownership. The
   convenience keg must own no command; no installation should start an agent.
   Verify synthetic configuration/conversation/credential markers are unchanged.
6. Do not delete the saved monolith keg or snapshot as cleanup. Verify the
   retention policy and record residual kegs/processes for separately authorized
   teardown. Steady-state agent retention still requires the persistent
   `cercano-agent` exclusion in **every** supported upgrade/cleanup context;
   this is not uninstall protection or external-runtime retention.

### Failure/recovery acceptance matrix — bounded evidence and remaining gates

| Scenario | Required observation and operator recovery |
| --- | --- |
| Ordinary dependency-first upgrade without manual migration (separate snapshot) | Recorded ordinary upgrade succeeds and selects component links (records124/125); the former expected-conflict assertion was obsolete. Direct `brew link` against the still-linked monolith separately fails without overwrite (134). Capture actual behavior in any fresh authorized fixture; never overwrite links to force a result. |
| Missing CLI artifact/dependency or failed install after unlink/agent install | Stop before convenience upgrade. Record partial kegs/links and unchanged markers. On this pre-convenience path only, explicitly `brew unlink fixture/cercano/cercano-agent` and/or `brew unlink fixture/cercano/cercano-cli` for components actually installed; then `brew link fixture/cercano/cercano` with no overwrite. Verify canonical old paths/hashes and old command smoke. If link fails, stop; restore the disposable snapshot, not arbitrary files. |
| Failure during/after convenience upgrade | Capture state without cleanup. Restore the saved **disposable machine snapshot** (including tap, Cellar, links and isolated state); do not assume `brew link cercano` can select a saved old keg after the convenience replacement. Verify old ownership/hashes and synthetic state after restore. |
| Successful migration then independent component/convenience A/B upgrades | Verify partial upgrade/repository-lag behavior, no double command owner, no automatic agent launch, and preserved state. Installed and session-serving versions are distinct evidence. |
| Cleanup/idle/new-worker/reconnect and incompatible activation | Follow the closeout checklist with prepared/admitted state and unchanged external runtime paths. Retention diagnostics plus canonical hashes and fresh worker identities are required; exit code or one surviving process alone is insufficient. |

The linked case outcomes record bounded packaging passes; snapshot rollback and
real A/B runtime/activation cases remain unrun. Record each further scenario as
pending/pass/fail/blocked with versions, revisions,
archive hashes, Homebrew/macOS versions, sanitized logs, before/after ownership,
state markers and recovery outcome. Documentation and inert offline tests cannot
mark this matrix passed. Final signed-package and real local inference tests
remain separately authorized release gates.

## Remaining acceptance gates

* Installed-user applicability of the established historical monoliths, safe
  post-convenience snapshot rollback and remaining migration/failure-recovery
  acceptance. Bounded packaging passes do not close the whole matrix.
* Broader native package/platform qualification beyond the recorded isolated
  install/upgrade/uninstall, partial-set and repository-lag cases. The mixed
  historical-byte agent fixture is not a genuine A/B split-release runtime test.
* Real inference after idle/later work/restart under the accepted unchanged
  external-runtime boundary, human acceptance, and actual changed-source A/B
  compatibility. No bundled llama closure or external cleanup safety is supplied.
* Final signed/notarized-package clean-Mac smoke and supported platform/trust
  qualification. Then separately authorized public asset/provenance integration
  and publication review; the live/local promotion acceptance gates remain closed.
