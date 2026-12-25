# Everyday development launcher: operation and live cutover

## Data-default correction (2026-10-30)

The source shell/Python launcher and installed `~/bin/cercano` now default to
`~/.config/cercano`: its existing `config.yaml` and `conversations.db` are used
in place, never copied or overwritten by preparation. Explicit
`CERCANO_DEVELOPMENT_STATE` still selects isolated state. A nonempty
`CERCANO_CONVERSATIONS_DB` is accepted only when it exactly matches the selected
state's `conversations.db`; other paths are explicitly refused before setup or
database access. Existing incompatible legacy stores require explicit interactive confirmation
for an offline upgrade. Approval can stop incompatible hosts, disconnect sessions,
and interrupt work; unsaved progress may be lost. Decline until active work is
finished. There is no silent migration. Path ownership,
privacy and canonical-path checks remain enforced (no automatic permission repair).

The separate-default/cutover details below describe the earlier workflow, not
the corrected default or the current installed wrapper hash. The installed
wrapper's default alone was edited statically, preserving its embedded repo path;
it was not executed.

## Current boundary

The source launcher publishes immutable generations and acquires an authenticated development host; it no longer uses the earlier fail-closed-only stub. This is a development workflow, not the packaged singleton launcher. **The approved launcher cutover completed on 2026-10-27:** `~/bin/cercano` was replaced using static-only checks, without executing either launcher. The installed launcher's SHA-256 is `99f14bdf3815401086a283e23aaf6e344991968d95c31fcd0a77640a48d4b4ce`. The original is preserved at `~/bin/.cercano-launcher-backup-65xn2gpz/cercano`, SHA-256 `d37ee44856fd8ef34aaec5091a5c9ad265bfc67378d847edde0cdc67459256fc`. No native credentials were accessed, no real-model test was performed, and no agent was stopped during this cutover. The packaged launcher path was not changed. The actual ordinary-launcher A/B acceptance has passed with compiled hosts/workers and injected synthetic providers; see [acceptance evidence](../../efforts/dev-host-generations/everyday-launcher-acceptance-evidence.md). This is not real-model or native-credential qualification.

Normal compatible-state launch is non-disruptive; the explicitly confirmed legacy
store upgrade described above is the exception. For isolation, select a new
`CERCANO_DEVELOPMENT_STATE`: initial provisioning copies only the existing server
config YAML and creates separate new state, without copying legacy history or
native credentials. The default `~/.config/cercano` instead uses ordinary config
and history in place. See [build and wrapper generation](self-dev.md#layout--build)
for separate module builds, build-only publication, and no-clobber installation.

## Pinned transport recovery (candidate branch)

The reviewed lifecycle changes already on `main` (including `4f0d8809d8d`)
validate ordinary pinned reconnects against the same host, conversation and
ownership epoch. This is **not generation migration**: publishing a newer build
never authorizes discovery, acquisition or launch during transport recovery.
Fresh credential-policy attestation and contract/schema/owner checks remain
mandatory. Stale or retired bindings require explicit reopen/resume.

The `fix/pinned-disconnect-observation` candidate adds independent idle transport
observation, so recovery no longer depends on an event subscription or chat RPC.
The watcher shares the existing bounded, serialized fresh-transport recovery gate;
it does not dial through the ordinary auto-launch watcher. One failed transport
gets one automatic attempt. After a transient failure, a later user send may
start one new bounded validation attempt **before** sending that new request.
Ongoing task/event subscriptions and the idle watcher cannot retry the cached
failure. Concurrent callers waiting on an attempt share its result. Authentication,
authorization, credential-isolation and lifecycle refusals are not demand-retried.
Close stops and joins observation; late validation cannot install a connection.
TCP readiness alone is never sufficient to report Connected.

The candidate UI announces an idle or streaming outage, keeps an unreachable
status visible after failure, and distinguishes delivery uncertainty from transport
recovery. Connection notices classify authentication, policy, unreachable and
reopen-required errors while underlying diagnostic errors remain available.
No request is automatically resent, including a stream interrupted after an
intermediate final response. Inspect the conversation before submitting again.
The reachable recovery action after a transient outage is the existing send action,
not a new reconnect command. Failed pre-send validation reports that the request
was not sent; interrupted RPCs retain the uncertain-outcome warning and are never
replayed or queued for later delivery. Recovery never launches a stopped host or
moves ownership. This candidate is not landed or installed.
See [candidate verification](pinned-disconnect-verification.md) for reproduction,
repair verification and limits.

## Automatic first-launch preparation

Prerequisites: Python 3.9+, the supported native Go build toolchain, and on macOS working ad-hoc codesigning. Use canonical absolute paths without symlink aliases. The state parent must already exist, be owned by you, and not writable by others.

The landed source launcher automatically bootstraps an absent default `~/.config/cercano` (or an explicitly selected new state). No provisioning command or environment variable is needed for the default. It serializes setup using a persistent private sibling lock, publishes a signed build-only generation in a temporary private sibling directory, then invokes that binary's early `prepare-development --new-state` command before normal publication/acquisition. Concurrent first invocations wait for preparation; they never inspect a half-written state. Temporary bootstrap builds are removed; the lock file remains to preserve lock identity.

The early command creates mode-0700 state and a development-owned v2 store and copies mode-0600 config through the existing implementation. Discovery remains `config.DefaultPath()`: `~/.config/cercano/config.yaml` (not `XDG_CONFIG_HOME`). It does not enter normal startup, open legacy databases, or resolve native credentials. Build/preparation output is captured rather than relayed to avoid secret disclosure.

Missing source config or failed bootstrap build leaves the destination absent. Empty, partial, or unsafe existing destinations are not adopted or repaired. Supported incompatible legacy stores require the explicitly confirmed offline upgrade described above; preparation itself does not migrate them. Failure after exclusive creation leaves partial state for inspection and future launches refuse it. Diagnose that failure and deliberately choose a new destination rather than deleting or repurposing original data. Existing valid state is reused without recopying config.

Preparation automatically creates `$CERCANO_DEVELOPMENT_STATE/config.yaml` as a
private regular file (0600) in the private state directory (0700). It copies the
source byte-for-byte: settings, comments, credential references and any inline
secrets are preserved without logging their contents. The original file and its
permissions are unchanged. No native credential contents, auxiliary configuration
files, or legacy databases/history are copied. Existing destinations are never
overwritten, even on repeated preparation. Later launcher builds use this same
development config, not another copy of the original. Edit the development copy
privately if you want different settings; re-running preparation is not an update
mechanism. An already prepared state missing its config is not automatically
adopted or repaired; inspect the failure before selecting a new destination.

Credentials must already be provisioned separately for that profile. Production dependency construction can read native credentials **read-only**, after store preflight. Runtime processes preserve the caller's credential policy: `CERCANO_DISABLE_CREDENTIALS=1` still blocks access, while an absent variable or `0` permits credential admission. Build subprocesses are credential-disabled; this does not make an ordinary production run credential-free. Shared configuration/auth mutation, credential migration, login/refresh writes and setup changes are not supported through this host. Do not use this guide's examples to touch real credentials during candidate validation. Build commands do not need them.

### Cloud versus local prerequisites

`cloud_only` is supported without `modelhost.yaml`, a local runtime, or an embedding engine. It uses the configured real cloud provider; this does not guarantee credential/network/inference success or provide an open-model fallback.

Local `open_only` and mixed lanes instead need an **already-running, API-compatible coexistence-protected modelhost**, with selected models configured and prewarmed. Place an explicit private regular `modelhost.yaml` in the new state:

```yaml
run_dir: /absolute/canonical/private/protected-modelhost-record-directory
```

This pins the exact protected record directory. Ordinary pre-existing unprotected modelhosts are not sufficient. The host verifies the protection assertion and attaches only; it does not bootstrap, upgrade, launch, replace or prewarm the runtime. Local cold starts are unsupported here. Supported engines are `llama_server` and `mistralrs`, not Ollama or an in-process fallback. See [prepared dependency details](../../source/server/cmd/cercano/development_host_production.md).

## Everyday launch, reuse, and exact reconnect

The source launcher defaults to `$HOME/.config/cercano` (not isolated state) and
automatically prepares it if absent. For isolated state, set
`CERCANO_DEVELOPMENT_STATE` to a new canonical absolute path with an existing,
owned parent not writable by others. The source-template changes are landed;
an already generated wrapper is not automatically refreshed. Use the checkout
entrypoint, setting `CERCANO_REPO` explicitly here (or only when intentionally
overriding an installed wrapper's embedded checkout):

```bash
export CERCANO_REPO=/absolute/canonical/Cercano
export CERCANO_DEVELOPMENT_STATE=/absolute/private/parent/cercano-review-state
"$CERCANO_REPO/source/server/scripts/cercano-launcher.sh"
```

A plain invocation fingerprints source/toolchain inputs, publishes or validates a complete signed generation under `state/generations`, then acquires a **new conversation**. Same inputs reuse the generation and authenticated host; they do not reconnect a prior conversation. Same-generation host acquisition is serialized, including concurrent callers; distinct conversations can share that host. Source changes select another generation, leaving prior binaries and sessions intact. Fingerprints include all `source/` bytes, including untracked/ignored inputs, so apparent “same Git commit” alone does not imply reuse. Fingerprinting can be expensive.

The ordinary launcher uses the publisher's `publish-current --root ABSOLUTE`
operation (with the same repo/signing options), which collects inputs once to
select the fingerprint-named generation and validate reuse or begin publication.
Warm reuse performs **one** full input collection instead of two; publication
performs **three** instead of four, retaining snapshot equality and the final live
recheck. Explicit `fingerprint` and `publish` APIs and initial-setup behavior remain
available unchanged. No persistent cache or ignored-path exclusions were added;
binary validation, signing resolution, and immutable exclusive publication remain.

Issue #82's supplied diagnostic measured one exact `inputs(sign=False)` collection
at 11.041s: SDK hashing 4.864s, developer toolchain hashing 4.187s, Go identity
1.359s, and source work under 0.6s. Removing the adjacent duplicate collection
addresses that measured redundant work, not the remaining hashing cost. Disposable
mock-toolchain tests verify the 2/4 versus 1/3 counts, corruption/input-change
refusal, snapshot/final checks, and launcher protocol/progress behavior. This does
not reproduce a reported 30-second launch or establish end-to-end latency, signed
build timing, or live host behavior.


Runtime socket paths must be short: `CERCANO_RUNTIME_ROOT`, if supplied, must name an existing canonical owned private directory whose resolved path is at most **38 bytes**. Otherwise the launcher creates a short private `/tmp/cd-*` root and saves its path in `state/runtime-root.json` under a lock. Keep that directory available; a missing saved root is a failure, not permission to discover a replacement runtime.

Acquisition writes a private immutable selection in `state/selections/<conversation>.json`. Identify and save the **exact selection for your conversation**, not “latest” by timestamp (concurrent invocations make that ambiguous). It contains generation, endpoint, token-file path, host/build/store identity, conversation and ownership epoch. Treat selection and token material as private; do not edit identities or overwrite original selections.

```bash
SELECTION="$CERCANO_DEVELOPMENT_STATE/selections/EXACT-CONVERSATION.json"
"$CERCANO_REPO/source/server/scripts/cercano-launcher.sh" --dev-host "$SELECTION"
```

Explicit `--dev-host` validates that saved generation and executes its pinned CLI; it neither builds current source nor creates a new attachment owner/host. It must validate the same authenticated host and epoch. Exiting the TUI or `/host detach` **retains ownership and independent work**; `/host reconnect` reconnects that exact owner. Do not substitute a plain invocation when the intent is to resume.

That exact-selection rule is for **terminal reconnect** of a live session: it keeps
the conversation on its current owner with no interruption. UI reopen (the
conversation history picker) is intentionally different: it sends `LifecycleResume`
to the **latest launcher-published host** (`state/current-target.json`), so a
reopened conversation lands on the newest build and the old host is handed over
or recovered per the destination resume contract. The intended workflow: rebuilds
publish new generations; old hosts keep serving their live sessions
uninterrupted; reopening a conversation migrates it forward. Same inputs reuse
the generation's authenticated host, so reopening when the latest host is also
the owner exercises the same-host contract cases.

Three tiers participate: the **session client** (CLI), the **agent host**
(development-host, one per generation), and the **runtime host** (model-host,
shared). The runtime host migrates to the newest compatible generation on
replacement; agent hosts lazily re-attach to the current runtime host, so
runtime handover does not orphan sessions or their local-model access.

## Explicit lifecycle management

In the TUI, `/host list` reports lifecycle state. `/host detach` closes the attachment, not the task or host. Detach before `/host release`, `/host retire`, `/host acquire`, `/host transfer <destination.json> <unique-handover-id>` or `/host claim <destination.json> <handover-id> <receipt>`. `/host reconnect` reattaches after management when the retained owner is still valid.

Management-only CLI calls do not attach a TUI:

```bash
LAUNCHER="$CERCANO_REPO/source/server/scripts/cercano-launcher.sh"
"$LAUNCHER" --dev-host "$SELECTION" --dev-host-action list
# Only after attachments/work have drained and you intend to relinquish ownership:
"$LAUNCHER" --dev-host "$SELECTION" --dev-host-action release
# Only after all ownership/work has drained and retirement is intended:
"$LAUNCHER" --dev-host "$SELECTION" --dev-host-action retire
```

Release relinquishes the conversation owner; retire retires the host, not just the current TUI. Server admission checks remain authoritative: live attachments, running independent work, callbacks and unresolved ownership/handover state can block release, transfer or retirement. A refusal is not an invitation to kill the process or delete records. Inspect `list` and private host logs; wait for work to finish or resolve the specific outstanding work explicitly. Unrelated owners remain protected.

Transfer requires an exact compatible destination selection and unique handover ID:

```bash
"$LAUNCHER" --dev-host "$SELECTION" --dev-host-action transfer \
  --dev-host-destination "$DESTINATION_SELECTION" --dev-host-handover "$HANDOVER_ID"
# If source relinquishment is uncertain, explicitly retry the SAME transfer/receipt:
"$LAUNCHER" --dev-host "$SELECTION" --dev-host-action transfer \
  --dev-host-destination "$DESTINATION_SELECTION" --dev-host-handover "$HANDOVER_ID" \
  --dev-host-receipt "$RECEIPT"
# If source relinquishment succeeded but the destination claim response was lost:
"$LAUNCHER" --dev-host "$SELECTION" --dev-host-action claim \
  --dev-host-destination "$DESTINATION_SELECTION" --dev-host-handover "$HANDOVER_ID" \
  --dev-host-receipt "$RECEIPT"
```

Pending is unresolved work, not success. Preserve the exact source/destination, receipt and ID; do not begin a fresh transfer to bypass it. Source-first orchestration checks and fences source quiescence before preparing B, so a definite busy refusal creates no B participation. Unknown prepare/commit outcomes remain fenced rather than being canceled on a timeout. An explicit destination claim alone cannot complete a transfer that the source has not yet relinquished. Successful CLI transfer/claim returns `Selection` in its JSON output; it does **not** rewrite the original selection file. Save the returned selection privately as a new file under this state's `selections/` for subsequent exact reconnect, or use the TUI's updated in-memory selection. Old epochs are not valid substitutes.

A recorded host that is unreachable or retired is **never automatically respawned**. A failed start retains a durable `.starting` intent and logs; later calls refuse replacement. Even after retirement, a plain same-generation invocation is not a restart mechanism. There is no documented automatic repair/garbage-collection command here: preserve evidence and resolve the record deliberately under a separately reviewed recovery procedure. Do not delete locks, intents, host records, tokens, generations or state to force retry. There is no automatic deletion or retention sweep of published generations or old data.

## Launcher cutover reference: historical preparation and future replacements

The approved 2026-10-27 replacement is recorded above. The procedure below preserves the pre-cutover preparation reference for future replacements; it is not a statement that the installed launcher is still old, nor authorization for another replacement.

Target: `/Users/bryancostanich/bin/cercano`. The historical pre-approval warning was: **Do not execute the old script, install over it, or run a candidate against production.** For future preparation, do not touch real application state or native credentials. The installer is explicit and no-clobber; it cannot replace an existing file or symlink and has no `--force` path.

For a future replacement using the landed implementation in the **main repository**, the main operator can prepare a candidate with the following commands. Confirm `MAIN` is the actual canonical main checkout containing the landed revision, not a feature worktree. The example main path is intentional and must be verified by the operator. The installer embeds its own checkout root, so invoking a worktree installer and planning to override `CERCANO_REPO` later is not an acceptable installed artifact.

```bash
MAIN=/Users/bryancostanich/git_repos/cercano-ai/Cercano
OLD=/Users/bryancostanich/bin/cercano
umask 077
STAGE=$(mktemp -d /tmp/cercano-cutover.XXXXXX)
STAGE=$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$STAGE")
# Read-only evidence of the installed file; never invoke it.
shasum -a 256 "$OLD" > "$STAGE/installed.before.sha256"
stat -f '%N %Sp %u:%g %z %m' "$OLD" > "$STAGE/installed.before.stat"
bash "$MAIN/source/server/scripts/install-launcher.sh" --destination "$STAGE/cercano"
bash -n "$STAGE/cercano"
bash -n "$MAIN/source/server/scripts/cercano-launcher.sh"
# Parse Python without importing/executing it or writing __pycache__.
python3 - "$MAIN/source/server/scripts/cercano-launcher.py" <<'PY'
import ast, pathlib, sys
ast.parse(pathlib.Path(sys.argv[1]).read_text(), filename=sys.argv[1])
PY
# Inspect embedded default and compare bytes; diff exit 1 means different, not failure.
grep -n 'REPO=' "$STAGE/cercano"
if cmp -s "$OLD" "$STAGE/cercano"; then
  echo 'Candidate unexpectedly identical; investigate before approval'
else
  diff -u "$OLD" "$STAGE/cercano" > "$STAGE/launcher.diff" || test "$?" -eq 1
fi
shasum -a 256 "$OLD" > "$STAGE/installed.after.sha256"
stat -f '%N %Sp %u:%g %z %m' "$OLD" > "$STAGE/installed.after.stat"
cmp "$STAGE/installed.before.sha256" "$STAGE/installed.after.sha256"
cmp "$STAGE/installed.before.stat" "$STAGE/installed.after.stat"
shasum -a 256 "$STAGE/cercano" > "$STAGE/candidate.sha256"
printf 'Review candidate and evidence in %s; installed path untouched\n' "$STAGE"
```

These are **reference commands to prepare**, not evidence that these exact commands were executed. They stage only in a new private temp directory, inspect the installed file read-only, and perform syntax/static checks without executing either launcher. Static success does not demonstrate isolation, A/B behavior, credential safety or runtime acceptance. Retain the original hash, diff and candidate hash for review.

For any future replacement, stop before activation. Approval must cover acceptance evidence (including the completed synthetic actual-launcher A/B exercise), the landed revision, embedded main path, candidate hash and a separately agreed replacement/rollback operation preserving the original script. This reference authorizes no new replacement. The earlier approval-pending warning applied before the approved 2026-10-27 cutover; that installation is complete, but it did not qualify native credentials or real-model operation.
