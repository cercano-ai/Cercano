# Google Workspace OAuth foundation — integration limitations

## Current offline evidence ceiling

The [support ledger](../verification/google-workspace-policy/support-ledger.json)
at `0e6ce6707cf0` records **20 constrained offline source/host tool IDs** and
**64 target-app deferrals, 33 wider-service deferrals and one excluded auth ID**.
The [strict support table](google-workspace-strict-support.md) defines the exact
selected branches and literal grants. The 20 are a ceiling across separate
checkpoints, not a single installed or live catalog. No additional Slides,
Calendar or Sheets work is accepted beyond the already pinned branches.

The twentieth ID, [`gmail.gmail_tools.draft_gmail_message`](google-workspace-strict-support.md#create-one-recipient-free-gmail-draft),
creates one recipient-free draft via `gmail.users.drafts.create`. Explicit
selection and literal `https://www.googleapis.com/auth/gmail.compose` in both
host-approved and actual granted scopes are required. It sends no mail and does
not replay an ambiguous write. Source `c52dea4a` and synthetic host `edd0fae3`
plus the withheld-issuer-grant case `67afae09` are offline evidence only, not
installed or live Gmail evidence.

The [reviewed `installed19` fixture](google-workspace-strict-support.md#authority-and-accounting)
at `d5cf2351` adds only `gtasks.tasks_tools.get_task` to pinned `installed18`
(`a603bb17`). Retained normal/race passes cover the exact 19-tool shell catalog
and cleanup without dispatch, and direct dispatch with synthetic final HTTPS:
one bodyless Tasks GET per approved success or reset case, with no replay.
Without literal `tasks.readonly`, both modes reject initialization, not an
individual tool call. The fixture contains no Gmail draft; the 20th source/host
ID does not establish `installed20` evidence. `original5` remains the package
harness default, not a default product runtime.

These fixtures do not close production installation, licensing, native/platform,
registration, human scope approval, Google assessment, live or release gates.
Default activation remains disabled.

## Historical evidence checkpoints (2026-11-30)

### Drive and Sheets18 source/host and earlier installed fixtures

The reviewed Drive metadata source and dedicated host test are pinned at
`e811fce9c1e4`. Only opt-in rename and/or description on the supplied file ID
(`gdrive.drive_tools.update_drive_file`) is selected. See the [Drive evidence
checkpoint](google-workspace-offline-verification.md#drive-rename-and-description-checkpoint)
for the independent static source review and the parent’s separate `-race` run
(6.874s), not a reviewer execution.

The [Sheets add-only checkpoint](google-workspace-offline-verification.md#sheets-add-only-checkpoint) adds explicitly selected
`gsheets.sheets_tools.create_sheet` (source `296248ffe9cf`, synthetic host
`692a71c430cd`): exactly `spreadsheet_id` and `sheet_name`, one `addSheet` request,
and no clear, copy, duplicate or values support. At the Sheets18 source/host
checkpoint, the offline ceiling was
**18 constrained offline / 66 deferred target app / 33 deferred wider service /
1 excluded auth** IDs. The separate reviewed `installed16` fixture (`866be5dfcde8`)
includes neither Drive metadata nor Sheets add. The [reviewed `installed17` fixture](google-workspace-offline-verification.md#installed17-drive-package-checkpoint)
at `02bdd4a82755` adds Drive metadata only: shell verifies the exact 17-tool
catalog and cleanup without dispatch; direct exercises Drive GET/PATCH through
synthetic final HTTPS. Without `drive.file`, initialization fails in both modes
before tools are available, not as a per-tool denial. Neither `installed16` nor
`installed17` includes Sheets add. The separate
[`installed18` fixture](google-workspace-offline-verification.md#installed18-sheets-package-checkpoint)
at `a603bb17` adds only Sheets tab creation to `installed17`. None of these
fixtures establishes live HTTPS, release approval or default activation.

### Earlier source, host and package checkpoints

**15-tool HOST baseline: `d19011d92c40`; subsequent reviewed SOURCE-runtime
snapshot: Docs16 at `5b50eaccb8c2`.** These are distinct evidence boundaries,
not broad read/write support or a single combined acceptance run. The strict
support table and ledger as committed at `a0a6aff3c999` describe the earlier
15-tuple source snapshot: runtime checkpoint
`ae015c141977` added ten selected tuples to the five historical Tasks/Calendar
tuples. At that snapshot, 15 of 84 target-app IDs had constrained implementation
and 69 were deferred; 33 wider-service IDs were deferred and one auth ID excluded.
Those counts apply only to the 15-tuple snapshot. An implemented ID does not
imply all branches. Drive rename/description and Sheets
values (`read_sheet_values`, including response-dependent error enrichment) were
not in either historical snapshot.

The [reviewed host checkpoint](../scratch/google-seven-app-host-review.md)
`d19011d92c40` covers all 15 tuples through real client/Lifecycle/private transport
with synthetic issuer/browser/credentials and final HTTPS: denial causes no
resource action, approved dispatch journals one action, ambiguous failures do not
replay, and disconnect drains/fences retained handles. Thus older statements that
five-tool host composition is untested are **historical**, superseded by this named 15-tool
host baseline. This is not production catalog, OS-keychain, package or live acceptance.
Expanded reconnect/new-generation and wider lifecycle cases remain missing.
MIME enforcement exists, but the host fixture reuses the production MIME validator;
it is not an independent oracle for every MIME/header constraint.

**Historical pre-timezone-fix failure:** [runtime completion](../scratch/google-seven-app-runtime-completion.md)
recorded 403 runtime passes under a scratch timezone-contained launcher. The
[preparation correction](../scratch/google-seven-app-preparation-fix.md)
recorded 63 unit passes but the then-maintained launcher exited **97** despite
403 runtime passes, with six blocked timezone-file accesses. This failed run is
retained as historical evidence, not the maintained launcher's later result.
The [timezone launcher fix](../scratch/google-timezone-launcher-fix.md)
subsequently records actual maintained-shell 403-pass/0-guard runs, including
clean and poisoned inherited timezone regression cases.

**Subsequent SOURCE-runtime review — Docs16 at `5b50eaccb8c2`:** the
[Docs replacement review](../scratch/google-docs-replace-review.md)
found no blocking defect in the bounded offline callable/discovery transport slice.
It records actual maintained-shell **455 runtime passes / 0 guard events**,
**5 normal + 5 optimized preparation regressions**, **63 stdlib passes**, and
**38 additional review probes / 0 guard events**. Guard totals apply to the
guarded runtime/probe runners, not a universal stdlib audit. The sixteenth tuple
is constrained Docs EDIT replacement through one `replaceAllText` action, not
arbitrary batch updates. This source review does not establish new-tuple Go-host
composition or 16-tool package acceptance. These are attributed named-snapshot
reports, not reruns for this documentation pass.

**Historical `original5` package evidence (still the test assembler default).** The
[real-bundle review](../scratch/google-package-real-bundle-review.md) records
`PASS_DISCOVERY_ONLY` for the pinned `fdc908353394` five-tool snapshot on Darwin
arm64 / CPython 3.13.9. This supersedes older absolute claims of no strict source
export/assembly/discovery evidence, but not full installed/application acceptance.
The [final builder review](../scratch/google-packaged-runtime-final-review.md)
records **PASS for static builder verification** at `368cf2da9e04`: the actual
retained **8,258-member assembly plus manifest** passes the unchanged production
builder in fresh canonical fixtures. This supersedes the
[builder rereview](../scratch/google-packaged-runtime-builder-rereview.md)
distribution-metadata admission blocker, not its retained historical failure.
Static admission is not production wiring, startup, provenance authentication or
lifetime/atomic launch protection.

The [corrected host review](../scratch/google-package-private-host-corrected-review.md)
records **PASS for bounded trusted-fixture acceptance** using the corrected
scratch host and **8,259 regular bundle files**, not the maintained harness or
production integration. Shell mode covers relocated launch, READY, initialization,
five-tool catalog and disconnect/cleanup; direct mode additionally exercises the
synthetic resource sequence through real `Http.request` and dispatch, substituting
the final HTTPS connection class. No real DNS/TCP/TLS is tested. Trusted-parent
capability selection and the pre-target descriptor gate are not inherited-capability
revocation or hostile-parent isolation; original inherited-listener failures remain
valid for their original predicate. The wrong-listener control proves missing-path
fail-closed rejection, not substitution between two valid listeners. Close/cleanup
does not prove graceful-EOF-only shutdown; kill/reap can also satisfy the result.

**Separate Docs host and attempt-oracle checkpoints.** The one-case Docs EDIT
host test (`bca0b6c0b266`) and [initial host review](../scratch/google-docs-replace-host-review.md)
covered the real permission loop with a synthetic final HTTPS connection. The
initial action journal could miss a rejected replay. The
[oracle fix](../scratch/google-docs-host-oracle-fix.md) (`f9e27fba09ed`) records
attempts before validation, separately from validated actions; the
[final narrow review](../scratch/google-docs-host-final-review.md) passed. Denial
produced zero attempts/actions, approved success and ambiguous post-send loss
produced one each (loss returned an error), and post-disconnect retained handles
added none. This supplements the 15-tool host baseline; it is not a new full
host audit. See the [Docs host checkpoints](../docs/google-workspace-offline-verification.md#docs-host-and-oracle-checkpoints)
for the normal/race runs and frozen boundaries.

**Reviewed `installed16` offline fixture — `866be5dfcde8`.** The
[independent review](../scratch/google-package-sixteen-host-review.md) passed on
Darwin/arm64 using the explicit anchored `source5b50eaccb8c2` bundle. Shell ran
the unchanged launcher, checked exact MCP catalog names, and closed/reaped the
stateless owner with generation drain and post-close admission fencing. It did
not dispatch the operations or demonstrate a successful MCP DELETE. Direct ran
one literal per tool across seven services, plus Docs terminal 401 and ambiguous
reset, with only the final HTTPS connection synthetic. Both modes rejected MCP
initialization with a reduced grant; neither proves per-tool missing-grant
rejection. Normal and race each passed shell and direct; the separate suites
passed 3 focused oracle tests and 53 package tests. See the
[installed16 ledger](../verification/google-workspace-package/private-host-acceptance.md#installed16-reviewed-offline-fixture)
for the exact counts, pin, attempt and Gmail oracles, and reproduction limits.

The [maintained `original5` promotion review](../scratch/google-package-private-host-promotion-review.md)
passed within its trusted-fixture scope (retained installed runs, not a fresh
installed rerun by that reviewer). The earlier
[registry-ownership finding](../scratch/google-packaged-composition-review.md)
was resolved within the [final composition review](../scratch/google-packaged-composition-final-review.md)
at `8c1305b7` for explicit verified-package wiring to the final dispatch
registry. That review did not execute the installed package or enable the nil
default. These bounded results do not complete Phase 9/10, approve product or
default activation, or establish portable installation or live behavior.

All selections require explicit policy and exact literal grants against actual
and host-approved scopes; full grants do not substitute for readonly spellings.
Gmail fresh send requires both `gmail.readonly` and `gmail.send` under
`https://www.googleapis.com/auth/`. No automatic refresh/redirect/retry/replay is
authorized; tested one-send failures do not prove cross-invocation deduplication,
atomic expiry/send or resolution of ambiguous remote outcomes. Trusted application
code/current UID/root remain authority boundaries: point-in-time path/ACL checks
are not atomic launch binding, lifetime protection or a hostile-code sandbox.

Project **2.7.1 / editable lock 2.4.2** remains unresolved, not a frozen root install.
`fastmcp-slim` and `py-key-value-aio` lack embedded license files; metadata fallback
is a license gap, not redistribution approval. Native/platform, genuine registration,
upfront human scope approval, Google assessment, live acceptance and release gates
remain open; default live activation stays disabled. Other-platform compile/source
checks are not native execution. No runtime/test execution, installs, live access,
plan/spec edits or commit were performed for this reconciliation.

[Exact Phase 6–9 status recommendations](../scratch/google-plan-status-reconciliation.md)
are advisory only. **The older checkpoints below retain their historical evidence
and limits; where they say fixes are underway, five is the current source ceiling,
or no strict assembly/host evidence exists, read them as dated historical claims,
not a contradiction of the bounded updates above.** No broad phase completion follows.


Google credential coordination, account surfaces, strict resource-only factory
and optional Lifecycle-owned private runtime/catalog have bounded offline evidence,
now including integrated client OAuth-to-tool acceptance with final independent
re-review **PASS with bounded caveats** (`scratch/google-client-acceptance-rereview.md`). They are not default-enabled Workspace tools, full Phase 5
acceptance, live Google or release readiness.

## Historical five-tuple bounded checkpoint (2026-11-29)

The historical one-tool implementation ceiling below is superseded by
`fdc908353394`: explicit trusted `ToolSetPolicy` selects only five exact
Tasks/Calendar tuples: `list_task_lists` → tasks.tasklists.list,
`get_task_list` → tasks.tasklists.get, `manage_task_list(action="create")` →
tasks.tasklists.insert (Tasks v1); `list_calendars` → calendar.calendarList.list,
`manage_calendar(action="create")` → calendar.calendars.insert (Calendar v3).
See the [exact callable/alias/grant/branch table and evidence](google-workspace-offline-verification.md#historical-five-tuple-checkpoint--bounded-package-evidence-2026-11-29).
Literal `https://www.googleapis.com/auth/` grants are independently required:
`tasks.readonly` for Tasks list/get, `tasks` for Tasks create,
`calendar.readonly` for Calendar list, `calendar` for Calendar create. Full grants
are not substitutes for readonly spellings. Neither identity grants nor candidate
catalog metadata confer tool authority; no default policy or activation is supplied.

Independent five-tuple rereview records **219 runtime / 18 reviewer / 45 tracked
historical policy tests passing**, zero blocked events in runtime/reviewer runs.
Calendar structural schema plus aggregate preflight enforces **16384-byte**
discovery JSON and installed ZoneInfo; list-token values survive exact discovery
form encoding under the unchanged **32768-character** URL limit. One-operation
facades, separate entry/send budgets, no redirects/refresh/retry, post-connect
liveness and cleanup invalidation remain. Covered failures do not replay; atomic
expiry/send, cross-invocation replay prevention and ambiguous post-send outcomes
are not resolved. Full five-tool production host/admission/resource composition
is **untested**; prior one-tool Go/client evidence is not promoted to that claim.

`5dba109cfed7` plus independent inspector rereview records **38/38 host tests**
and exact **89-wheel** static archive/RECORD/metadata closure PASS (**148 active /
451 inactive** declarations), not dependency execution. Separate independent
interpreter review passes bounded controls, Python **3.13.9 arm64 regular GIL**,
selected native stdlib smoke loads, actual rename relocation and **1382-file**
runtime hash/mode equality. It supersedes the old interpreter-profile blocker,
not dependency execution (reviewed separately below), application or full bundle
acceptance. Literal-root
read allowance is not recursive; exact denied-read/write/IPv4/IPv6 controls,
scrubbed environment and trusted non-optimized harness remain prerequisites.
These bounded system controls are not a hostile-code sandbox; current UID/root
and trusted application code remain authority boundaries.

Root version mismatch **project 2.7.1 / editable lock 2.4.2** remains explicit,
not frozen-lock consistency. `fastmcp-slim` and `py-key-value-aio` lack embedded
license files despite Apache-2.0 metadata; full notices/native licensing and
distribution review remain open.

The independent [dependency-runtime review](../scratch/google-package-dependency-runtime-review.md)
records **PASS** for checkpoint `f654989f87fe`: **89 distributions / 148 active
requirements**, selected native dependency smoke and actual directory-rename
relocation, with owned runtime (**1382 files**) and dependency (**6475 files**)
inventories unchanged in file sets, sizes, hashes and modes. All **three focused
tests** pass; the optimized host entrypoint fails closed before scratch creation
or target execution. Controls repeat before targets and after relocation; targets
use `-I -S -B` and a scrubbed environment. This supersedes the earlier RUNNING
dependency-task claim only for this bounded host checkpoint. It is not exhaustive
native-image validation, a hostile-code sandbox, or Workspace application/bundle
acceptance.

The static service descriptor has an independent [static review](../scratch/google-single-operation-review.md)
that found operation-closure and MIME-validation gaps despite **8 passing tests**.
Fixes are underway; no fix result or integration acceptance is established here.
The extension remains inactive/unaccepted, and broad runtime work remains unaccepted.
Neither expands the reviewed five-tuple ceiling or establishes broad seven-app
support. Application behavior, strict source/export identity, full real bundle
assembly/verification and **full Phase 9** remain unaccepted; production
composition, genuine registration, human scopes, Google verification/assessment,
live acceptance and release/default activation remain gated. No tests, shared
runtime, network, installs or commits were used for this docs-only reconciliation.

## Historical application checkpoint

The following evidence retains its original one-tool fixture boundary.

## Current bounded resource/application checkpoint (2026-11-28)

This section supersedes earlier absence/full-startup statements below **only for
the bounded resource-only composition**. Maintained `workspace_app.py` validates
an explicit strict `ApprovedToolPolicy` before upstream imports, creates a fresh
`auth=None` app with only the real patched `gtasks.tasks_tools.list_task_lists`,
and restores task-local policy after lifespan. Its ceiling is Tasks v1 and exactly
`https://www.googleapis.com/auth/tasks.readonly`; identity scopes in host grants
are not broader tool approval. No default policy, runtime or product inventory
approval is supplied. Ordinary full upstream startup remains excluded, not enabled.

Go Lifecycle owns the optional private runtime generation and exact-allowlisted
catalog through normal MCP permission/origin adaptation. Fresh admission binds
revision/identity per attempt. Disconnect, Fence, revision change and Close remove
catalog/readiness and invalidate cached handles. The initial-admission cancellation
and serialized-waiter fix passed independent race re-review. The epoch/pre-install
argument is inspected, not a deterministic scheduling regression; transient
catalog registration during cancellation can still be observable before drain.
Cooperative native calls and synchronous generation drain are not forcibly
interruptible or independently deadline-selected.

### Completed bounded contract/concurrency evidence (2026-11-28)

`scratch/google-contract-closure.md` and `scratch/google-contract-closure-review.md`
record **53 maintained strict passes**, **4 preparation + 4 optimized preparation
passes**, independently repeated, with zero covered audit/sentinel attempts.
Standalone cold import/lifespan observes exactly one permitted urllib3 IPv6
`::1:0` capability bind and no forbidden events. Cold `--tests` also passes 53,
but disables entry profiling and does not recheck the cold forbidden list after
pytest: no independent whole-warm-phase zero-forbidden-attempt attestation is
claimed. Maintained-suite hook/sentinel accounting separately catches even
swallowed covered attempts. Six real factory pipeline resource outcomes make one
fake request each without refresh/replay; protocol/argument rejection makes none.
The persistence/independent-login/refresh exclusion closes only the trusted
one-tool factory contract under existing guards, not arbitrary upstream/native
code, heap erasure or durable restart. The parent marked the Phase 1 subtask done
for that bounded factory; no checkbox is edited by this documentation update.

`scratch/google-concurrency-closure.md` and its review add actual coordinated
store/two-Manager coverage. Outstanding issuer work holds the lock, so peer
Disconnect returns ErrBusy. Late success after cancellation withholds the token
and leaves payload/revision unchanged; joining releases the lock. The logout/
reconnect barrier is after actual refresh unlock and before Manager admission:
stale publication/admission fails, with no resurrection or reconnect overwrite.
Reconnect is synthetic store-level publication, **not browser/Login reconnect**.
Captured handles reject established generation or caller cancellation before
Close, while registered, with unchanged admission/network-dispatch counters.
Caller-only rejection now asserts a live generation both before and after; this
is not a claim about cancellation racing an in-flight request.

After adding those assertions, the parent independently ran offline
`go test -race ./internal/hostsvc/credentials ./internal/mcp_host -count=1 -timeout=90s`
from `source/server`: full-package PASS **19.714s / 7.297s**. Offline
`go vet ./internal/hostsvc/credentials ./internal/mcp_host` exited **0** (both with
`GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`). The independent Go reviewer supplied
a **static pass**, not a runtime pass: its guessed `/opt/homebrew/bin/go` path
failed before execution. The parent run supplies the actual runtime evidence.

The earlier ready-disconnect-pending checkpoint is superseded by
`scratch/google-ready-disconnect.md` and `scratch/google-ready-disconnect-review.md`:
independent normal **14.145s** / race **15.000s** PASS. A fresh ready generation's
current handle succeeds through the strict tool loop and admits its active
revision before actual client `DisconnectGoogle` returns `LocalRemoved`. Without
closing that owner, the test observes disconnected/nonready status, empty catalog
and bounded generation-artifact drain (`transport.lock` allowed), then a changed-
revision, logged-out empty-payload tombstone. Both active and tombstone revisions
reject admission; the formerly working handle fails without changing the exact
resource journal or adding issuer refresh. This is eventual idle-ready cleanup,
not in-flight cancellation, process-table proof or exhaustive issuer interleavings.

The parent marked Phase 3 lifecycle tests done only for bounded one-tool offline
coverage. Like Phase 1's trusted-factory contract closure, this is not full
inventory/product/live acceptance. Phase 3 broader upstream activation stays
blocked; Phase 6 human scope approval and assessment stay blocked. Next requires
human supported-feature/exact-scope selection, genuine registration and explicit
authorization for future additional installs/native/live work, plus deployment/
provider dataflow evidence for assessment. This one-tool checkpoint used the
existing venv rather than an installed-wheel runtime; the later installed
fixtures above do not establish production installation.
User-approved **option 2 only** [upstream packaging validation](../verification/google-workspace-upstream/packaging.md)
built, offline-installed with existing dependencies and statically verified the
unchanged upstream 2.7.1 wheel on Darwin arm64. Independent review passed **101
wheel RECORD rows** and offline `uv pip check` (**110 packages, all compatible**).
The historical missing-setuptools/wheel failure is superseded only for that
bounded upstream artifact. Scopes remain unapproved; release packaging/activation
and live gates remain blocked. Post-list atomic registration exclusion is
still unproven: canceled handles fail, but the generic visibility gap is neither a
new demonstrated security bypass nor solved. No production/default change follows;
broader native/platform/live/release gates remain unchanged.

Recorded earlier evidence (not rerun for this documentation update):

- `scratch/google-resource-server-rereview.md`: unsuppressed cold bootstrap and
  current-source strict regressions independently passed, **48 tests historically**
  (superseded by the 53-pass closure above). Guards start
  before imports; missing policy fails before dependency/Tasks import; real factory
  and lifespan execute. Exactly one permitted AF_INET6 (Darwin family 30) bind to
  `::1`, port 0, is urllib3's local ephemeral capability probe, **not outbound
  traffic, authentication or a serving listener**. No forbidden events. Literal
  zero-bind claims are withdrawn. `scratch/google-cold-probe-promotion.md` records
  the maintained `verification/google-workspace-private/cold_bootstrap_probe.py`.
- `scratch/google-resource-server-host-verification.md`: actual unchanged factory
  app through inherited fd3/4/5 production launcher/owned host, normal and race
  PASS for `TestPrivateUpstreamIntegration` with
  `CERCANO_PRIVATE_UPSTREAM_PYTHON` explicitly set. One-tool discovery, fake Google
  success/401 without replay, missing scope, disconnect and cleanup pass. Its
  MIME/IPv6 preconditioning is not cold-import evidence; the separate probe is.
- `scratch/google-private-application-integration.md`: actual Lifecycle -> Registry
  discovery/Execute -> strict factory -> fake Google, normal and race PASS for
  `TestPrivateApplicationIntegration`, six subtests (absent-runtime,
  catalog-rejected, disconnect, fence, revision, close). It seeds coordinated
  memory-store credentials; it does not perform OAuth. A one-match fixture-only
  assertion adapter adds mandatory openid/email to expected host grants without
  bypassing policy, authentication or token/identity checks.
- `scratch/google-private-application-rereview.md`: independently repeated opted-in
  actual Lifecycle integration under race PASS, plus focused race PASS across
  googleworkspace/mcp_host/server (`TestPrivateApplication|TestLifecycle|
  TestPrivateCatalog|TestGoogle`). Opt-ins are required: ordinary runs may SKIP.
- `scratch/google-private-ui-state.md`: focused CLI normal/race tests and vet PASS.
  Modal labels whitelist `ready`, `setup-required`, `unavailable`, legacy `disabled`;
  unknown values fail to UNAVAILABLE. Settings says `see Google account`, not
  always disabled. New requests/errors/closed streams clear stale readiness.
  Consent, credential connection, upstream readiness and tool approval are separate.

**Bounded integrated client flow independently re-reviewed: PASS with bounded
caveats** (`scratch/google-client-acceptance-rereview.md`); no new blocking
harness/security defect found. This supersedes the earlier “not yet one integrated client OAuth-to-tool
flow” statement, not the broader acceptance gates. The latest closure section in
`scratch/google-client-acceptance.md` records actual client Connect and synthetic
OAuth callback/exchange into an isolated coordinated store, followed only by trusted
explicit strict runtime startup. Strict agent tool-loop denial leaves the resource
journal empty; approval executes the single approved Tasks tool. Active admission
refresh rotates distinct access/refresh tokens and revision; the stale generation
rejects it without resource replay, drains, and requires explicit restart. Restart
is ONLY in-process reconstruction over a retained memory backend/coordination root,
not durable native/process restart. Reconnect/disconnect invalidate cached handles.

Deterministic before-tools/list-response cancellation/drain, bounded ready-child
exit/no-restart observation (then explicit restart), client-only OAuth-stream Close,
and bounded nonblocking FIFO cleanup are covered. These do NOT prove post-list
atomic publication exclusion (not an established security bypass) or exhaustive
scheduling/stress. Bounded outstanding-issuer lock/cancellation and post-unlock
admission interleavings are now covered above, not every possible interleaving. The historical intermittent startup
failure's root cause is still unknown; it is not asserted fixed. Four artifact
byte checks and fixture guards remain, with only an exact append-only synthetic
resource evidence path allowed. See [exact normal/race commands and recorded
results](google-workspace-offline-verification.md#current-bounded-resourceapplication-checkpoint-2026-11-28):
latest independent fresh-ready review normal PASS **14.145s**, race PASS
**15.000s**, superseding historical 12.323s/14.537s passes; parent-reported offline
`go vet ./internal/server` exit 0. The linked record preserves the exact report
commands/environment. No tests rerun here or broad-suite claim.
Rereview qualifications: refresh cleanup is asynchronous; explicit old-owner Close
establishes drainage before restart, not immediate post-refresh drainage. Not every
Close has a local timeout; the five-second join reports failure and the 90-second
test timeout is the final process bound. Ready-exit checks do not assert numeric
exit status or long-duration no-respawn. Historically the post-disconnect handle
was already stale after reconnect; that limitation is superseded by the fresh
working-handle disconnect regression above, not erased from the earlier record. Issuer fakes
are not complete authorization-code/PKCE validators, artifact checks/pins are not
a provenance audit, and client-only Close proves pending login cleanup, not
cancellation of explicit host StartPrivateTools.
Native/bootstrap/keychain, durable process restart, packaging/platform, live,
product approval and default-activation limits remain. This is not full Phase 5,
real Google, broad product/tool inventory or packaged release acceptance. Earlier fresh-test-app-only composition is superseded by the
actual factory and Lifecycle evidence above, not discarded or relabeled as broad
acceptance. Historical unchanged-source **11 failed / 3 passed** is not a result
for the strict patch; older **30-case + 4 preparation** results remain historical.

Authority remains trusted current UID/root, not same-UID malware isolation or an
OS/native-code sandbox. Cold instrumentation checks known Python paths/credential
names, not arbitrary native behavior; it does not exercise an inherited host
listener. Host tests use a canonical per-user temporary authority with unchanged
validation; home ancestor ACL rejection remains unresolved for deployment, not
relaxed. Namespace validation/connect/unlink is not atomic; already-admitted
remote effects cannot be recalled. Native keychain/browser, Linux runtime, Windows
(fail-closed coordination), strict-adapter release packaging/runtime, sustained SSE/load,
complete reconnect/owner-exit scheduling, genuine registration, scope approval,
Google verification/security assessment and separately authorized live/release
acceptance remain gates. No default Workspace activation is authorized.

## Earlier slice records — historical, superseded where noted

The records below retain their original evidence boundaries. Any statement that
application/factory wiring is absent, tools are always disabled, or only a fresh
test app was composed describes that earlier checkpoint, not current source.
The current checkpoint above takes precedence; it does not grant live approval.

Google-only native credential coordination, validated identity, explicit
disabled-by-default host configuration, and retained agent lifecycle wiring are
implemented and offline verified. Generic endpoint-bound HTTP MCP transport is
implemented and independently reviewed. Owned-private transport (`859123214639`)
and metadata/launcher (`bf28e21fd12c`) foundations now have actual production-host
synthetic MCP integration evidence, but no enabled production Google/upstream wiring. Credential-free account RPCs and the Connect Google UI
are implemented, mock-tested, and independently source-reviewed with no blocking
finding in the bounded review (see google-workspace-offline-verification.md).
Workspace tools remain
disabled: this is not full end-to-end integration. No Google account was accessed,
app registered, or live sign-in performed.

## Ownership and contract

Cercano owns the Google Desktop OAuth registration, browser consent, refresh,
credential storage through `secrets.Store`, local status, and disconnect/revoke.
The community `google_workspace_mcp` is intended to provide tools only. It must
never receive refresh tokens or persisted credentials. Future integration must
supply only short-lived access tokens, not place tokens in MCP environment
variables, command arguments, config files, or logs.

`NewManager` requires an explicit registered client ID and a nonempty, unique
supported-feature scope set. There are no default Google scopes or fabricated
client credentials. Register a Google Desktop OAuth client and configure its
metadata through the implemented disabled-by-default host configuration. A desktop client secret, if required by
Google, is public application metadata, not a confidential client credential.
Use one Manager per connection. Keys are namespaced `google-workspace:<connection>`;
connection identifiers must be stable and application-controlled, not account
identity claims. Grants obtain immutable subject and verified email from Google's
fixed authenticated HTTPS UserInfo endpoint before publication; refresh rejects
subject mismatch. Legacy payloads without identity require reauthentication.
Status describes the stored validated identity and local grant state, not
continuing remote authorization. Identity scopes are explicit, not auto-added.

The browser flow binds IPv4 loopback on an ephemeral port, uses random state and
S256 PKCE, requests offline access and consent for the entire configured scope
set upfront, and validates callback host, method, path, origin, state cardinality,
and code/error exclusivity. Invalid callbacks do not consume the attempt; valid
callbacks are one-shot. The five-minute flow/context closes the listener. Token
HTTP is HTTPS to fixed Google endpoints, bounded in time and response size, and
never follows redirects. Provider bodies and transport errors are not exposed.

Refresh is serialized, starts 30 seconds before expiry, preserves an omitted
refresh token, and persists rotations before returning an access token. Initial
consent must return a refresh token and explicit sufficient granted scopes;
refresh responses may omit scopes and then inherit the stored grant (OAuth token
response semantics), but an explicit reduced scope response fails closed.
Configured required scopes are checked on every credential load. There is no
external-token import or Google token introspection in this unit.

For coordinated credentials, disconnect commits revision-fenced local logout
before attempting remote revocation using the refresh token (access token
fallback). Already-logged-out records advance the tombstone revision without
revocation, fencing pending login while preserving user-visible idempotence.
Legacy isolated CRUD managers retain revoke-then-delete behavior. Failure to
confirm remote revocation is surfaced separately from local mutation failure. Rejected/unpersistable newly issued
browser grants receive best-effort revocation. No auxiliary token retry file is
created. A lost response or malformed provider response can prevent cleanup;
Google account settings remain the recovery path. `invalid_grant` requires new
sign-in; it does not silently delete local credentials or infer account identity.

## Limitations ledger

| Item | Owner | Evidence / present boundary | Workaround and cost | Disposition |
|---|---|---|---|---|
| Google HTTP/session integration | Cercano integration maintainer | Generic endpoint-bound HTTP MCP and injected per-request resolver are implemented/reviewed (`internal/mcp_host/http.go`; HTTP verification below). No production Google resolver/session wiring. | Bind actual identity, grants, expiry and coordinated revision to each request; invalidate sessions on disconnect/replacement and test integrated races. Already admitted remote work cannot be recalled. | Blocking Google enablement; transport alone is not Workspace readiness. |
| Identity, configuration and retained lifecycle | Cercano host/credential maintainer | Implemented/offline verified: fixed authenticated UserInfo, legacy reauthentication, disabled-by-default config, `OpenGoogleStore` startup composition, cancellation/fence/drain. See identity verification below. | Genuine metadata and approved scopes still required; configuration changes require restart. Native/browser acceptance remains separate. | Implemented slice; not live acceptance. |
| Account UI/RPC surfaces | Cercano UI/RPC maintainer | Implemented and mock-tested; bounded independent source review found no blocker. Google/Settings/Account race tests and full agentclient/MCP tests pass. See [verification](google-workspace-offline-verification.md). | Loopback peers cannot prove absence of forwarding. Unary/initial-stream client errors are not universally sanitized; current UI substitutes generic copy. Future callers must preserve that boundary. Old-server interoperability was not independently exercised. | Offline account surface complete with stated review limitations; no live or Workspace-tool acceptance. |
| Supported-scope configuration | Cercano feature owner | `Config.Scopes` is mandatory, explicit and testable; partial/empty grants and expanded required scopes fail closed. The [feature/tool/scope inventory](google-workspace-scope-inventory.md) is complete as an initial six-app read-oriented review draft and remains UNAPPROVED; it is not a full upstream catalog or a settled supported read/write product inventory. | Define a reviewed supported-feature matrix and pass its full scope union upfront. Cannot enable production login until configured. No administrator privileges are implicitly selected. | Pending configuration; ownership/upfront-consent decisions remain settled. |
| Actual upstream strict token contract | Cercano + upstream MCP maintainer | [Audit and executed probes](google-workspace-phase1-audit.md) pin `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. Historical unchanged-source probes with mocked Google remain 11 failed / 3 passed: fabricated grants, synthesized/sliding expiry and alternate credential/scope fallbacks. Direct helpers do not establish full HTTP reachability or general persistence safety. | Selected trusted host issuance metadata over an owned local HTTP channel with an inherited prebound Unix listener; see implementation record below. Reviewed private transport and metadata/launcher foundations and production-host synthetic integration pass; the experimental real Tasks sample patch passes bounded direct-tool tests. Bounded single Tasks sample composition passes normally and under race, independently reviewed in `scratch/google-final-composition-review.md`; full upstream resource-server startup, production application composition and complete lifecycle/login/refresh/persistence acceptance remain required. Maintain notices, frozen pins, rebases and review. | Blocking; no enabled production binding or completed strict adaptation; bounded independent sequential harness review complete with no blocking harness defect. |
| Upstream runtime prerequisites | Cercano release/test owner | User-authorized project-local CPython 3.13.9 / uv 0.9.13: seven imports and 27 baseline tests pass. Historical uncached setuptools/wheel failure is superseded only by [option-2 packaging validation](../verification/google-workspace-upstream/packaging.md): unchanged upstream 2.7.1 built/offline-installed with existing dependencies and statically verified on Darwin arm64; independent review passes 101 wheel RECORD rows and offline pip check, 110 compatible. | Use [durable pinned harness](../verification/google-workspace-upstream/README.md); separate reviewed offline fixtures through `installed19` are not production installation. Future additional installs/native/live work require separate authorization; genuine metadata and approved scopes remain gates. | Bounded upstream static package/install acceptance only; strict contract, release packaging/activation and live gates remain blocked. |
| Google registration / verification | Cercano app owner | Client ID is required; no registered credentials supplied, no verification claim made. Scope sensitivity/verification depends on the final supported scope inventory. | Register Desktop app, configure consent branding/test users, assess sensitive/restricted scope verification and any required security assessment. Testing-mode refresh-token lifetime and organization policy may limit use. | Pending external setup and Google approval as applicable. |
| Remote-host callback topology | Cercano host/UI maintainer | Listener is on the server process's `127.0.0.1`; opener is injected. No manual/OOB or remote relay fallback. | Supported topology is browser and Manager on the same desktop only. Remote/container hosts need a separately reviewed local broker/forwarding topology; do not expose callback on all interfaces. | Explicitly unsupported in this unit. |
| Shared credential coordination | Cercano host maintainer | Google-only native-secret adapter and revision-fenced manager paths are implemented: locked bootstrap, conditional login publication, refresh snapshots, request admission, and revision-aware disconnect. Missing coordinated records retain a tombstone revision so disconnect fences pending first login. Legacy/unrecognized records are rejected, not migrated. | Production wiring must route every Google participant through this authority and exclude legacy writers. No other provider is migrated. Retained host wiring through `OpenGoogleStore` is implemented/offline verified; real native-keychain acceptance remains pending. | Implemented coordination/lifecycle slice, not full product acceptance. |
| Private lock authority / platform support | Cercano credential maintainer | Google opts into descriptor-relative no-follow traversal, owner/ancestor/ACL checks, and root-identity validation. Lock files must be private, regular, single-link, and current-user-owned. Darwin tests cover unsafe ancestors, replacement, and ACL rejection. | Symlinked or ACL-bearing authority paths fail closed. Linux is cross-compiled, not runtime-tested. Windows and other unsupported platforms reject Google coordination until audited native equivalents exist. Local filesystem/flock semantics and trusted root/current UID are assumptions. | Explicit platform limitation; other providers' locking behavior unchanged. |
| Refresh rotation persistence failure | Cercano credential owner | Refresh rotations are persisted before returning access tokens; a failed save returns `ErrCredential` without releasing the new access token. Google may already have invalidated the previously stored refresh token. | Repair credential storage and retry; if Google rejects the old refresh token, reauthentication is required. No atomic transaction spans Google rotation and local persistence. | Explicit recovery limitation. |
| Runtime verification | Cercano release/test owner | Offline mock transport, memory-secret, guard, callback-handler and local-loopback tests pass. No real keychain, browser launch, Google HTTP or Workspace API was exercised. Actual production-host synthetic MCP integration passed normally/race with production Python admission/launcher and a memory store. The single real upstream Tasks sample also passes bounded MCP composition normally and under race, independently reviewed in `scratch/google-final-composition-review.md`; this is not full product/startup/tools-inventory acceptance. | Authorized manual desktop acceptance and platform keychain coverage remain necessary; do not interpret Go test success as full integration success. | Outstanding. |

## Earlier coordination and upstream gates

The earlier foundation assertions that native bootstrap/lock-root selection,
host configuration, validated identity and lifecycle wiring were absent are
superseded. `source/server/internal/hostsvc/credentials/google.go` implements
Google-only native bootstrap and a stable private home-relative lock authority;
`source/server/cmd/cercano/google.go` supplies `OpenGoogleStore` to the retained
lifecycle. Coordinated manager paths are implemented, not categorically rejected.
Raw legacy/noncanonical records remain rejected rather than migrated. All Google
participants must use this authority; no other provider is migrated. Darwin
filesystem/ACL tests are not real native-keychain acceptance; Linux has compile/
vet evidence only, and Windows coordination intentionally fails closed.

The [Phase 1 audit](google-workspace-phase1-audit.md) supplies the recovered pin
and source findings, superseding any missing-audit/pin assertion. Executed
strict probes now confirm failures in unchanged upstream code (11 failed, 3 passed);
full strict upstream acceptance remains blocked. Reviewed private foundations and
the bounded experimental Tasks adaptation are recorded below; these are not
enabled production wiring or complete upstream startup acceptance. The [current scope inventory](google-workspace-scope-inventory.md) supersedes the
older incomplete read-only table as an initial six-app review draft; it remains
candidate-only and UNAPPROVED, not a full catalog, final read/write product scope
or permission to sign in. Supported scopes, genuine app registration, Google consent/verification,
production resolver/session wiring and separately authorized live acceptance all
remain gates. Keep Workspace tools disabled until those gates are satisfied.

### Selected implementation record and new bounded evidence (2026-11-28)

The user approved continued trust-boundary work. The selected implementation is
trusted host issuance metadata carried with the exact request over an owned local
HTTP metadata channel, using a host-prebound Unix listener inherited by the owned
child. No diagnostic tokeninfo production authority or new signing service is
selected. This is a brief implementation record, not a new design/specification
or plan, and does not change scope or permission policy.

Authority comes from the host's directly received OAuth response and exact-token
UserInfo/transaction provenance, not requested scopes, caller assertions or bearer
possession. Google documents opaque access-token tokeninfo as diagnostic; the
reviewed sources do not establish its required production operational contract.
This is not a blanket prohibition or an access-token JWT/JWKS validation claim.
Actual grants and the original conservative host-derived expiry must stay bound
to the same admitted token/revision; UserInfo alone proves neither grants nor
client identity. No new default scopes are introduced.

Immutable coordinated access snapshots are implemented at `e16e4266e3a8`; expiry
origin was fixed at `6c5a303ad48f` by anchoring before token HTTP work and rejecting
lifetime consumed by token/identity latency. The independent admission review
found numeric `%d`/`%f` formatting exposed synthetic bearer/identity fields despite
String/GoString redaction. The parent reproduced it and fixed an unconditional
`fmt.Formatter`; fresh parent race tests for `./internal/googleworkspace` and
`./internal/hostsvc/credentials` passed. This closes the reported formatting
bypass, not deliberate accessor/reflection disclosure. The review's original P2
is historical in light of that correction.

A separate macOS synthetic probe passed using actual FastMCP 4.1.4 / uvicorn
0.44.0 on CPython 3.13.9: Go-prebound AF_UNIX, current-UID-owned 0700 directory /
0600 socket, inherited listener, bounded readiness, real HTTP MCP
initialize/initialized/list/call/DELETE, request-local metadata reaching the tool,
and missing/duplicate/body-mismatch rejection before MCP. Owner EOF, child death,
EOF during delayed startup and invalid bootstrap FD cases passed; no synthetic
bearer appeared in child output. Guard controls denied AF_INET, DNS and subprocess;
the final transport run had zero unexpected guard blocks. Connected socketpair
input to uvicorn's listener API failed with EINVAL; that is not proof socketpair
HTTP is impossible. The durable upstream guard was not changed.

The authority is the trusted desktop **current UID/root boundary**, not a sandbox
or protection from same-UID malware/root. EOF is asynchronous; already-admitted
work may execute and cause remote effects. Local fencing/closure does not promise
immediate Google revocation or rollback. The probe did not import Workspace
startup/provider/tools or call Google; it did not test actual host SIGKILL,
application disconnect/reconnect races, sustained SSE/load, Linux runtime or
Windows. Python audit guards are not OS/native-code sandboxes.

The early synthetic-marker probe above is historical feasibility evidence. The
following reviewed foundations supersede its implementation-in-progress boundary:

- Owned-private transport `859123214639` implements inherited-listener ownership,
  readiness/cancellation fencing, bounded kill/reap, exact immutable attempt
  snapshots and no automatic replay. Review findings were corrected: root,
  generation and socket continuity are revalidated before admission/dial/cleanup;
  replacement paths are preserved; case-insensitive protocol-only header
  reconstruction strips caller credential/metadata/idempotency channels. Bounded
  re-review found no blocking finding in those fixes.
- Metadata/launcher `bf28e21fd12c` binds the exact token/body/headers to trusted
  identity, actual grants, original expiry, revision, generation and fresh nonce.
  Python enforces schema, deadline, replay capacity and request-local revocation.
  Encoding is not fresh admission: callers must invoke `AdmitAccess` each attempt.
  The selected mechanism is private local host issuance metadata, **not an auth
  broker, tokeninfo authority or new signing service**.
- The earlier plain reused-worker ContextVar reproduction remains valid for a
  queue without context transfer, but is not a blocker for the installed MCP
  **2.3.0** ordinary stateful HTTP path: its context-aware streams and dispatcher
  propagate each message's sender context. Durable actual FastMCP 4.1.4 / uvicorn
  0.44.0 tests distinguish three successive requests by bearer hash, grants,
  issued-at, consumed nonce and current admission-object identity, while all
  previous request objects are inactive with empty tokens. No caching or waiver
  of revocation was introduced. Detached/background/SSE/reconnect modes and other
  SDK versions are not thereby accepted.
- Launcher bootstrap/shutdown exceptions now terminate with only the fixed
  `private launcher failed` line, not raw tracebacks. Durable negative tests cover
  secret-bearing factory/startup/cancellation/shutdown failures and descriptor
  cleanup. This does not sanitize arbitrary trusted-code output or pre-boundary
  import failures.
- Actual exported `StartOwnedPrivateHTTP`, SDK initialize/discovery/tools,
  `Manager.AdmitAccess`, coordinated memory store, metadata encoder and production
  Python launcher/admission passed synthetic host integration normally and under
  `-race`. The canonical per-user temporary root is made from
  `EvalSymlinks(os.TempDir())` plus `MkdirTemp` and accepted by unchanged production
  `NewPrivateAuthority`. The original home ancestor ACL rejection remains correct;
  no ACL/permission relaxation or native-keychain acceptance is implied. Distinct
  per-request authority, no replay of an MCP mutation error, mocked refresh revision
  fencing, mocked disconnect denial, close/drain and canceled startup passed.
  Delayed startup uses a timer, not an observed lifespan marker; this is not a
  dropped-connection mutation test.
- Parent-reported fresh race suites for `googleworkspace`, `hostsvc/credentials`,
  `mcp_host` and `filelock` passed **with both** `CERCANO_PRIVATE_HOST_PYTHON` and
  `CERCANO_PRIVATE_METADATA_PYTHON` set to the existing venv Python. Without those
  opt-ins the Python integration tests can skip.
- The unactivated experimental patch imports and directly calls the real Tasks
  `list_task_lists` sample with synthetic approval. Review fixes enforce verified
  pinned archive/blob provenance before copy, explicit checks surviving `-O`, an
  exact Tasks GET destination ceiling, disabled redirects/refresh, and fixed
  credential-unavailable 401/403 copy without login advice. Recorded results:
  **30 guarded cases and 4 preparation tests pass normally**, with the same
  **4 preparation tests passing under `-O`** in the fixes report. The parent also
  reports the **30 guarded cases passing under `-O`**; no rerun was performed
  for this documentation reconciliation.
  The single Tasks sample also passes bounded MCP composition normally and under
  race, independently reviewed in `scratch/google-final-composition-review.md`.
  This is not full upstream resource-server startup, production application
  composition, an approved tool inventory or release readiness.

### Earlier bounded verification reconciliation (superseded checkpoint)

Parent-reported full four-package race suites (`./internal/googleworkspace`,
`./internal/hostsvc/credentials`, `./internal/mcp_host`, `./internal/filelock`)
passed with all three opt-ins pointing at the existing venv Python:
`CERCANO_PRIVATE_HOST_PYTHON`, `CERCANO_PRIVATE_METADATA_PYTHON`, and
`CERCANO_PRIVATE_UPSTREAM_PYTHON`. An earlier combined run failed at missing-scope
child startup while the independent reviewer regenerated the shared strict-copy.
The exact original failure cause was not captured; concurrent preparation is not
a definitively proven cause. Three sequential race repetitions of the bounded
composition and a full sequential four-package race rerun passed. Concurrent
preparation/testing is unsupported; the upstream verification README requires
sequential-only runs. These are reported results, not tests rerun for this
docs-only reconciliation.

The independent final review (`scratch/google-final-composition-review.md`)
confirms only one real Tasks `list_task_lists` sample on a fresh test FastMCP app,
with production admission/private host transport and synthetic provider/Google
HTTP: normal and race PASS, not full product/startup/tools-inventory acceptance.
Full upstream resource-server startup and production application composition
remain engineering work. Scopes/tool inventory remain unapproved; live Google,
platform/keychain and release gates remain separate and blocked.

Continuity checks reject replacements visible at validation, not atomically
namespace-racing connect/unlink. Trusted current UID/root, replace-and-restore and
inode reuse remain residual boundaries; this is not a same-UID sandbox or
race-proof endpoint pinning. Cleanup deliberately retains unsafe/replaced paths
and unexpected contents. No native Linux/Windows, host SIGKILL, arbitrary
descendant containment, sustained SSE/load, live Google or keychain acceptance is
claimed. Already admitted effects cannot be recalled. Current upstream remains
disabled; tool/scope approval and live/release gates remain blocked. Historical
unchanged-source 11-fail/3-pass probes are not results for the experimental patch.

Evidence: `scratch/google-private-transport-{implementation,review,fixes,rereview}.md`,
`scratch/google-private-metadata-review.md`,
`scratch/google-private-launcher-{review,fixes}.md`,
`scratch/google-private-host-integration.md`, and
`scratch/google-strict-adaptation-{review,fixes}.md`. Token lifetime and numeric
formatting corrections described above remain in force. These are recorded
reports and parent-reported results; no tests were rerun for this docs-only update.

### Historical integration baseline

The recorded offline baseline reran Google/secrets package tests, focused
`TestDisconnectAbsentKeychain`, and both package race suites with
`GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`; all passed. This is retained historical
foundation evidence, not current host/upstream or live end-to-end acceptance.

## Token-only HTTP transport slice (2026-11-28)

MCP host supports explicit nonsecret HTTP endpoint/credential references and an
injected per-request credential resolver. Existing stdio configuration and tool
permission behavior remain intact. The HTTP transport restricts credentials to
the configured endpoint, rejects redirects and unsafe URLs, uses HTTPS remotely,
and permits only the narrow literal-loopback HTTP case. Missing resolver fails
closed. SDK stream retries are disabled; failed tool calls are not replayed.

Local fake-server tests exercise actual SDK initialization, discovery and calls,
credential rotation/admission, config persistence, cancellation/shutdown,
401/404/connection failures and single mutation attempts. Independent review
reproduced two echo leaks (previous bearer after rotation and JSON-escaped bearer
in multiline SSE); permanent regressions fail before fixes. Bounded in-memory
session history and complete-event JSON sanitization close those cases. Resource
limits fail closed. This is protection against accidental/raw/JSON token echoes
from a trusted endpoint, not prevention of arbitrary malicious encoding by a
server that has already received a bearer token.

Independent re-review found no blocker; full MCP-host race tests, focused normal
tests, vet and whitespace checks passed. Parent reran the full MCP-host race suite
with offline Go settings successfully. Production Google resolver/session wiring
and real upstream remain disabled pending strict upstream contract acceptance;
this transport slice alone does not expose Workspace tools.

### Superseding pinned upstream runtime evidence (2026-11-28)

The initial Python 3.14.6 missing-dependency observation is historical, superseded
by authorized project-local CPython 3.13.9 / uv 0.9.13 provisioning with the frozen
upstream lock (blob `0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5`). See the
[durable harness](../verification/google-workspace-upstream/README.md) for exact
artifact pins, provisioning, guard restrictions and interpretation. Recorded
repository-root commands (not rerun for this documentation update):

```sh
bash verification/google-workspace-upstream/run-offline.sh guard-check # expected exit 97; one import-time DNS denial
bash verification/google-workspace-upstream/run-offline.sh imports     # exit 0; seven imports
bash verification/google-workspace-upstream/run-offline.sh tests       # exit 0; 27 passed
bash verification/google-workspace-upstream/run-offline.sh contracts   # exit 1; 11 failed, 3 passed
```

The latter three modes report zero blocked events; contracts have no setup
errors. This is source-only readiness, not installed-wheel acceptance: the
offline packaged build failed because setuptools/wheel requirements were not
cached. Actual pin execution uses mocked identity/service/storage boundaries,
not live Google or integrated HTTP. JWT probes show delegation, not JWT acceptance;
raw/session helper probes and populated proxy-store mocks do not prove full
request-route reachability. Passing identity/close/raw-conversion controls do not
prove general no-persistence, login/refresh exclusion or lifecycle safety. The
Python audit guard is not a native-code/OS sandbox. No auth adaptation or
production binding was made. Bounded independent review reran all modes
sequentially with the same results (27 passed; 11 failed / 3 passed; guard 97;
imports passed), finding no blocking harness defect for sequential use. These
are overlapping probes, not 11 vulnerabilities; absent authoritative attestation
is not proof that live expired Google tokens are accepted. Installed dependency
files/hashes were not independently revalidated. Shared pytest basetemp makes
this harness sequential-only. See `scratch/google-upstream-review.md`. Detailed ignored reports:
`scratch/google-upstream-runtime.md` and `scratch/google-upstream-contract.md`.

## Identity and retained agent lifecycle (2026-11-28)

`config.GoogleWorkspace` is disabled by default. Registered Desktop client
metadata, stable connection, same-desktop topology and approved explicit scopes
(including identity scopes) are required. No defaults silently enable sign-in.
Setup validation runs before opening secrets, browser or Google HTTP. Startup
composition retains one lifecycle using `OpenGoogleStore`; fence cancels work,
and shutdown drains it without revoking the account. Configuration is frozen
until restart. Internal lifecycle/status APIs contain no credentials. The account UI/RPC slice is implemented and bounded-source-reviewed as recorded
above; production upstream wiring remains absent.

Independent review found one opener deadline propagation defect, reproduced by
an offline probe and fixed with a context-aware login entry while preserving the
legacy callback API. Permanent tests cover attempt timeout, caller cancellation,
shutdown, callback cleanup and manager release. The old coordination fixture
lacked validated identity; its timeout was reproduced, its fake UserInfo/payload
updated without weakening production checks, and bounded waits added.

Parent verification passed normal Google/credentials/config suites and targeted
race tests across googleworkspace, hostsvc/credentials, config, server and command
composition (`TestIdentity|TestLegacyIdentity|TestLifecycle|TestGoogle|
TestProductionComposition|Test.*Shutdown|Test.*Fence`). Implementer/reviewer vet
and targeted integration checks passed. All used offline Go settings and mock
Google/native-store dependencies. These are not live keychain/browser acceptance.

## Coordinated credential slice verification (2026-11-28)

Parent verification from `source/server`, with `GOPROXY=off GOSUMDB=off
GOTOOLCHAIN=local`, passed for `./internal/googleworkspace ./internal/secrets
./internal/hostsvc/credentials ./internal/filelock`: `go test ... -count=1`,
`go test -race ... -count=1`, and `go vet ...`.

Independent review reproduced two initial defects: logged-out disconnect did not
fence pending first login, and unsafe ancestor permissions allowed lock-root
replacement. Permanent regression tests failed before fixes. The fixes advance
logout tombstones conditionally and use a Google-only private lock authority.
A second independent review found no checkpoint blocker under the documented
root/current-user trust boundary; its tests, race tests, vet, targeted Darwin
probes, Linux/Windows test cross-compilation/vet and diff whitespace checks passed.
Cross-compilation is not runtime acceptance. No accounts/native keychain were used.

This coordination review preceded the identity/lifecycle and generic HTTP slices
recorded above; its then-outstanding host/identity/transport assertions are
superseded by those slices, not by full integration acceptance. User-surface
acceptance and production Google resolver/session wiring remain outstanding.
Pinned upstream baseline/strict probes have since executed as recorded above;
strict-contract acceptance and broader lifecycle coverage remain outstanding. Windows Google coordination intentionally fails closed.

Evidence records: `scratch/google-coordination-rereview.md`,
`scratch/google-lifecycle-implementation.md`, `scratch/google-lifecycle-review.md`,
`scratch/google-opener-fix.md`, `scratch/google-fixture-update.md`,
`scratch/google-http-implementation.md`, `scratch/google-http-review.md`, and
`scratch/google-http-rereview.md`. Earlier defect findings are historical where
subsequent fixes/re-review are recorded. Reported test results above are retained
verification records, not tests rerun during this ledger reconciliation.

## Historical foundation verification (superseded boundaries)

Commands run from the feature worktree's `source/server` with `GOPROXY=off` and
`GOTOOLCHAIN=local` (no dependency/toolchain installs):

- `go test ./internal/googleworkspace ./internal/secrets -count=1`: PASS.
- `go test -race ./internal/googleworkspace ./internal/secrets -count=1`: PASS.
- `go vet ./internal/googleworkspace`: PASS.

Tests cover configured scope requirements, fresh/missing/expired tokens,
serialized refresh and rotation persistence, omitted refresh token, changed
required scopes, malformed/provider/network errors with redaction, invalid grant,
read-only/disabled policy, storage failures, disconnect revocation and deletion
failure, callback state/host/origin/method/duplicate/replay rejection, PKCE exchange,
consent denial, cancellation/opener failure, missing refresh/scopes, cleanup after
save failure, redirect rejection, and coordinated-store fail-closed behavior.
Token/revoke HTTP uses a mock RoundTripper only. Browser-flow tests make HTTP
requests exclusively to their ephemeral local loopback callback, not Google.
No full server/CLI suite or end-to-end acceptance is claimed.
