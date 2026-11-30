# Google Workspace release readiness — PROVISIONAL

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


2026-11-29 · Docs-only consolidation within the existing approved
[spec](../efforts/google-workspace-integration/spec.md) and
[plan](../efforts/google-workspace-integration/plan.md).

**Blocked for live use and release. This is not the final Phase 6 report, full
Phase 5 acceptance, a compliance/legal verdict, or an approval to activate.** No
plan checkboxes or statuses are changed. No new tool, scope, runtime, registration,
account access, installation or deployment is authorized. Keep default activation
off; connecting credentials does not enable tools. Roles below designate work
responsibility, not named assignees or evidence of approval.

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

## 1. Evidence and what it establishes

The [setup guide](google-workspace-setup.md),
[limitations ledger](google-workspace-integration-limitations.md), and
[offline verification record](google-workspace-offline-verification.md) distinguish
current bounded evidence from historical checkpoints. Their current sections take
precedence only for that bounded slice; the older evidence below retains its
original one-tool composition boundary, not the current implementation ceiling.

- The strict resource-only `workspace_app.py` factory and optional Go
  Lifecycle-owned runtime/catalog have recorded offline normal/race integration
  and independent reviews for **one** real patched `list_task_lists` tool: Tasks
  v1, exactly `https://www.googleapis.com/auth/tasks.readonly`. No default policy
  or runtime is supplied. This is historical host-composition evidence; the five-tuple ceiling above
  supersedes it only for the reviewed strict runtime, not full host composition.
- Historical resource re-review recorded **48** strict passes; historical bounded
  contract closure and independent review (`scratch/google-contract-closure.md`
  and `scratch/google-contract-closure-review.md`) record **53 maintained strict
  passes**, **4 preparation + 4 optimized preparation passes**, zero covered
  audit/sentinel attempts, and standalone cold import/lifespan with exactly one
  permitted urllib3 IPv6 `::1:0` capability bind and no forbidden events (not
  outbound traffic or a serving listener). Cold `--tests` passes 53 too, but
  disables entry profiling and does not recheck its cold forbidden list after
  pytest; no whole-warm-phase independent zero-attempt claim follows. The
  maintained suite separately accounts for its covered hooks/sentinels.
  Persistence/independent-login/refresh exclusion is closed only for the trusted
  one-tool factory under existing guards, not arbitrary upstream/native code,
  durable restart or heap erasure. The parent marked the Phase 1 subtask done for
  this bounded factory, not broader support.
- Bounded client Connect, synthetic OAuth callback/exchange, explicit runtime
  startup, permission-denied/allowed agent tool-loop execution and refresh with
  distinct tokens/revisions have recorded independent **PASS with bounded
  caveats**. Restart evidence is in-process reconstruction over retained memory,
  not durable native storage or an OS process restart.
- The [unchanged-upstream harness](../verification/google-workspace-upstream/README.md)
  records seven imports and 27 baseline passes, but desired-safe contracts remain
  **11 failed / 3 passed** at pin `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`.
  These overlapping historical failures are not results for the strict patch or
  proof of live route exploitation. The unmodified pin remains blocked.

The bounded concurrency closure and independent static review
(`scratch/google-concurrency-closure.md` and `scratch/google-concurrency-closure-review.md`)
cover real lock/busy exclusion while the issuer response is outstanding, token
withholding with unchanged payload/revision after cancellation, and a logout/
reconnect barrier **after refresh unlock but before Manager admission**. Stale
publication/admission cannot resurrect or overwrite the synthetic reconnect;
reconnect is store-level, not browser/Login. Captured handles reject established
generation/caller cancellation before Close with no new admission/network dispatch.
Caller-only rejection now asserts a live generation before and after the call.
After that addition, the parent independently ran offline from `source/server`,
with `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`,
`go test -race ./internal/hostsvc/credentials ./internal/mcp_host -count=1 -timeout=90s`:
full-package PASS **19.714s / 7.297s**. Vet of the same packages exited **0**.
The independent Go reviewer passed static inspection only; its runtime attempt
failed at the guessed `/opt/homebrew/bin/go` path. Parent execution, not a
successful reviewer runtime run, supplies the actual runtime evidence.

The earlier ready-disconnect-pending checkpoint is superseded by
`scratch/google-ready-disconnect.md` and its independent review: normal **14.145s**
and race **15.000s** PASS, with exact commands/environment retained in the
[offline record](google-workspace-offline-verification.md). A fresh ready current
handle succeeds through the strict tool loop and active-revision admission before
actual client `DisconnectGoogle` requires local removal. Without owner Close,
status becomes disconnected/nonready, catalog empties and generation artifacts
drain within five seconds (`transport.lock` allowed). A changed-revision logged-out
empty-payload tombstone rejects admission, as does the former active revision;
the retained formerly working handle fails with no resource or refresh replay.
This proves bounded idle-ready cleanup, not in-flight cancellation or process-table
proof. Historical 12.323s/14.537s client passes remain superseded evidence.

The parent marked Phase 3 lifecycle tests done for bounded one-tool offline
coverage only. Like Phase 1 trusted-factory test closure, this is not full
inventory/product/live acceptance. **Phase 3 upstream activation and Phase 6 human
scope approval/assessment remain blocked.** Next requires human supported-feature/
exact-scope selection, genuine registration and explicit authorization for future
additional installs/native/live work, plus actual deployment/provider dataflow for
assessment. This one-tool checkpoint used the existing venv rather than an
installed-wheel runtime; the later installed fixtures above do not establish
production installation. Separately, user-approved
**option 2 only** [upstream packaging validation](../verification/google-workspace-upstream/packaging.md)
built, offline-installed with existing dependencies and statically verified the
unchanged upstream 2.7.1 wheel on Darwin arm64. Independent review passed **101
wheel RECORD rows** and offline `uv pip check` (**110 packages, all compatible**).
This supersedes the historical missing-setuptools/wheel failure only for that
bounded artifact; scopes remain unapproved and release packaging/activation and
live gates remain blocked. Post-list atomic registration exclusion remains unproven:
canceled handles fail, but the generic visibility gap is neither a new demonstrated
security bypass nor solved. No production changes/default activation follow.

These are recorded results, not tests rerun for this report. Synthetic Google,
memory secrets and opt-in fixtures do not establish actual deployments, real
Google behavior, provider policy compliance, full upstream startup, or a
production strict-adapter installation/runtime. Bounded upstream packaging success and source-import
readiness are not release readiness.

## 2. Known data flow versus deployment unknowns

1. **Cercano-owned OAuth host:** the same-desktop browser/loopback flow uses state
   and PKCE with explicitly configured registration and upfront approved scopes.
   The host obtains identity via fixed authenticated Google UserInfo, manages
   refresh, and stores grants through the existing native secrets API with
   coordinated revision fencing. Native keychain acceptance remains untested.
2. **Owned private child:** per-attempt short-lived access tokens and exact host
   issuance metadata (identity, grants, conservative expiry and revision) cross
   the owned private local HTTP channel over a host-prebound inherited Unix
   listener. This is not a tokeninfo authority, hosted broker or signing service.
   The child is resource-only: no refresh credentials, independent login or
   credential persistence are permitted. Tokens must not enter ordinary configured
   environment values, command arguments, MCP configuration, status, logs or errors.
   The child generation is lifecycle-owned and invalidated/drained, not necessarily
   a fresh process for every call. Neither process isolation nor short token life
   establishes a sandbox or a data-retention guarantee.
3. **Resource results to agent:** the single strict Tasks-list endpoint returns
   tool content through Registry/MCP permission handling to the agent tool loop.
   Google consent and tool-action permission remain separate. The loop has
   model-facing tool-result history (`source/server/internal/agent/toolloop.go`,
   `FlattenToolResults` and `toolResultBlocks`); tool content is not inherently
   confined to the child or desktop merely because credentials are.
4. **Potential configured inference and storage:** agent context can be sent to
   the configured inference route. [Routing documentation](cloud-routing.md)
   describes local/cloud destinations, redirects, backups and compaction; a route
   name or tool name alone does not guarantee local processing. The scope
   inventory's future candidates could expose messages, documents, cells,
   comments, calendar/task data and identifiers. They are not currently approved
   tools. Review derived summaries and conversation/history/log/cache/export
   paths as well as raw content.

This is repository design/source and bounded fixture evidence, **not an assertion
that a particular Google user's content has reached a provider**, nor proof that
all deployed storage/egress paths are enumerated. Required deployment evidence:
versioned flow diagram; exact enabled tools/scopes; effective endpoint, model,
profile, redirects/backups and compaction routes; storage/log/cache locations,
access controls, retention/deletion and telemetry; redacted representative traces.
Do not use real data to collect this evidence without separate authorization.

## 3. Verification and scope classification: known versus unresolved

The [UNAPPROVED inventory](google-workspace-scope-inventory.md), sections 2–8,
records primary Google sources fetched on 2026-11-28. This report did not fetch
or revalidate those pages. Read-only does not mean narrow, non-sensitive or exempt.

| Candidate scope | Established by the inventory's primary-source record | Remaining obligation / status |
|---|---|---|
| `tasks.readonly` | Meaning: view tasks; tier not established | **Unknown/blocked:** verify classification and verification requirements; one strict sample is not an exemption |
| `calendar.readonly` | Meaning: see/download accessible calendars; tier not established | **Unknown/blocked:** obtain authoritative classification; do not promote older sensitivity suggestions to fact |
| `drive.readonly` | Restricted, broad all-accessible-file read | **Blocked:** determine applicable verification and security assessment for actual storage/transmission |
| `documents.readonly` | Sensitive | **Blocked:** sensitive-scope verification determination; selected Docs tools also require restricted Drive read |
| `spreadsheets.readonly` | Sensitive, spreadsheet-file rather than tab boundary | **Blocked:** verification determination; do not silently add Drive scope from upstream family defaults |
| `gmail.readonly` | Restricted, messages/settings read | **Blocked:** restricted verification/assessment determination; label-only selection would still carry the pin's broad grant |
| `openid`, `email` | Identity semantics established, tier unverified in this review | **Unknown/blocked:** explicit identity approval and spelling/normalization evidence; no implicit `profile` or mailbox access |

The cited Drive/Gmail primary documents state that server storage **or
transmission** of restricted-scope data requires a security assessment. Whether
and how requirements, exceptions, deployment modes and Google review apply here
remains unresolved; local OAuth ownership or a read-only tool is not evidence of
an exemption. No assessment, verification approval, exemption or release
eligibility is established. Tasks-only scope selection would still require its
own reviewed determination, not inherit a hypothetical six-app verdict.

**Responsible roles:** app-registration owner and privacy/security reviewer,
with qualified policy/legal review where necessary. Required evidence: final
approved scope matrix; dated authoritative classifications; actual-deployment
verification/assessment applicability record; Google submission and disposition
where applicable; assessment evidence or documented basis for any claimed
exception. All remain **pending/blocked**, not implied by this report.

## 4. Inference/provider and Limited Use questions — unresolved

Privacy/security and inference-integration owners must produce a destination-
specific review before any Google content is enabled for model processing:

- Which provider/legal entity, model endpoint, account/product tier, region and
  effective backup/redirect/compaction routes receive raw or derived user data?
- What requests, tool results, outputs, identifiers, diagnostic logs, abuse logs,
  conversation state and caches are retained, where, for how long, and by whom?
  What deletion, access, incident and retention controls actually apply?
- Which subprocessors or onward recipients process data, under which terms and
  contracts? Are model hosting and inference provider distinct entities?
- Is training, fine-tuning, evaluation or general model improvement excluded by
  applicable terms **and** effective account settings? Is any opt-out or
  zero-retention claim evidenced for this exact product, rather than assumed?
- What Google API Services User Data Policy / Limited Use restrictions apply to
  access, use, transfer, derived data and model processing? What user-facing
  disclosures, consent and controls are required? OAuth consent does not itself
  approve onward model transmission or training; separate tool approval also does
  not settle those obligations.

**Status: unknown and blocking for the proposed data paths.** Required evidence:
dated provider terms and data-processing/subprocessor records, account-specific
retention/training settings, route/configuration snapshots, reviewed user
notices and consent UX, documented Limited Use analysis against actual flows,
and an accountable release decision. No provider terms, no-training guarantee,
user disclosure, or compliance determination is fabricated here. A local-only
proposal also needs evidence covering redirects, backups, ancillary processing,
logs/caches and local model/runtime behavior rather than a label alone.

## 5. Gate and evidence register

| Gate | Responsible role(s) | Concrete required evidence | Present status |
|---|---|---|---|
| Supported features and upfront scopes | Product/feature owner + human scope approver + security reviewer | Signed/recorded selection of individual features/tools, principal/data boundaries, exact scope union including identity; per-tool strict metadata/destination review | **Blocked:** six-app draft is complete as a draft only, not approved or a full catalog; five exact Tasks/Calendar tuples runtime-reviewed; full five-tool production composition untested |
| Genuine registration and consent | Cercano application-registration owner | Owned Desktop OAuth project/client metadata, branding, consent-screen configuration, designated test users, applicable publishing/organization restrictions and testing-mode lifetime review | **Blocked:** no genuine registration evidence supplied; installed-app client secret is public metadata, not a confidential user credential |
| Google verification/assessment | App owner + privacy/security reviewer | Evidence listed in section 3, tied to actual deployment and final scopes | **Blocked/undetermined:** no verification or exemption assumed |
| Provider/data disclosures | Privacy/security + inference owner + product disclosure owner | Section 4 evidence, reviewed notices, retention/deletion controls and effective route trace | **Blocked/unknown:** no provider retention, training, subprocessor or Limited Use conclusion |
| Package/install/build cache | Release/package maintainer | Reproducible frozen build/install from intended release artifacts, complete cached build requirements, platform-specific artifact hashes/provenance, install/startup/upgrade/uninstall evidence | **Partial, release blocked:** [authorized option-2 packaging](../verification/google-workspace-upstream/packaging.md) supersedes the historical uncached setuptools/wheel failure only for unchanged upstream 2.7.1 built/offline-installed and statically verified on Darwin arm64 with existing dependencies; independent review: 101 wheel RECORD rows, offline pip check 110 compatible. 38 host tests / exact 89-wheel static audit and bounded interpreter relocation pass separately; separate reviewed offline fixtures through `installed19` are not production installation or release validation; root 2.7.1/2.4.2 mismatch and license-file gaps remain; bounded dependency-runtime verification independently passed at `f654989f87fe` (89 distributions, selected native smoke and relocation), not application/full-bundle acceptance; no cross-platform, deterministic-rebuild or release approval |
| Native platform and authority path | Platform/security maintainer | Real supported-platform runtime tests, audited authority/ACL handling and supported filesystem behavior without weakening checks | **Blocked for product support:** bounded Darwin arm64 interpreter/dependency isolation, relocation and selected native smoke loads pass, not application or general platform acceptance; home ancestor ACL rejection retained. Linux cross-compilation is not runtime acceptance; Windows/unsupported coordination fails closed |
| Native keychain/browser and durable restart | Credential/platform maintainer + acceptance owner | Authorized native-store persistence across real agent/process restart; real browser consent; expiry/rotation, reconnect/disconnect, stale publication and recovery evidence | **Blocked:** retained-memory in-process reconstruction is not durable process restart; no real keychain/browser/account acceptance |
| Runtime concurrency and lifecycle breadth | Host/MCP integration maintainer | Deterministic post-list publication and broader issuer-response/reconnect/disconnect interleavings; drain/deadline behavior, owner exit and sustained SSE/load evidence appropriate to supported product | **Partial offline only:** bounded issuer lock/busy, cancellation withholding, post-unlock admission and canceled-handle cases pass; post-list atomic exclusion still unproven (not an established security bypass); fresh-ready client disconnect/tombstone/fencing/artifact drain independently pass; asynchronous cleanup, Close bounds, long no-respawn and startup-root-cause limits remain |
| Upstream maintenance and supported startup | Integration/upstream maintainer | Maintained strict patch/pins/notices, reproducible preparation, rebases and per-added-tool startup/persistence/fallback review | **Blocked for broader support:** ordinary full upstream startup excluded; unmodified upstream unsafe-contract probes still fail; shared preparation/testing sequential-only |
| Separately authorized live acceptance | Acceptance/release owner + designated account owner | Explicit account/platform/install/live-test authorization followed by recorded real consent, declined grants, supported calls, expiry/revocation, restart and disconnect results | **Blocked:** no authorization or live evidence inferred; no paid/account activity permitted by this report |
| Final release/default activation | Release authority + required human reviewers | Closed applicable gates, final reviewed readiness record and explicit release/activation authorization | **Blocked:** this provisional report changes no defaults, approvals, spec, plan or phase status |

## 6. Retained boundaries

Trust remains current UID/root, not same-UID malware protection or an OS/native
sandbox. Python guards observe bounded known paths, not arbitrary native code;
namespace validate/connect/unlink is not atomic. Already-admitted remote effects
cannot be recalled, and local logout is not confirmed immediate Google revocation.
Refresh rotation followed by persistence failure can require reauthentication.
Same-desktop browser/agent topology only: loopback does not attest co-location or
exclude forwarding/containers. No remote relay, service accounts, impersonation,
domain-wide delegation or administrator approval is introduced.

For full caveats and exact historical commands/results, retain the linked setup,
limitations and offline records, including `scratch/google-client-acceptance-rereview.md`
and `scratch/google-resource-server-rereview.md`. No tests, network requests,
installs, code changes, commits, pushes or landing were performed for this report.
