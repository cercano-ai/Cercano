# Google Workspace offline verification — 2026-11-29

## Current offline evidence ceiling

The reviewed Drive metadata source and dedicated host test are pinned at
`e811fce9c1e4`. Only opt-in rename and/or description on the supplied file ID
(`gdrive.drive_tools.update_drive_file`) is selected. See the [Drive evidence
checkpoint](#drive-rename-and-description-checkpoint)
for the independent static source review and the parent’s separate `-race` run
(6.874s), not a reviewer execution.

The [Sheets add-only checkpoint](#sheets-add-only-checkpoint) adds explicitly selected
`gsheets.sheets_tools.create_sheet` (source `296248ffe9cf`, synthetic host
`692a71c430cd`): exactly `spreadsheet_id` and `sheet_name`, one `addSheet` request,
and no clear, copy, duplicate or values support. At that source checkpoint, the
offline ceiling was
**18 constrained offline / 66 deferred target app / 33 deferred wider service /
1 excluded auth** IDs. The separate reviewed `installed16` fixture (`866be5dfcde8`)
includes neither Drive metadata nor Sheets add. The [reviewed `installed17` fixture](#installed17-drive-package-checkpoint)
at `02bdd4a82755` adds Drive metadata only: shell verifies the exact 17-tool
catalog and cleanup without dispatch; direct exercises Drive GET/PATCH through
synthetic final HTTPS. Without `drive.file`, initialization fails in both modes
before tools are available, not as a per-tool denial. The separate [reviewed
`installed18` fixture](#installed18-sheets-package-checkpoint) adds Sheets tab
creation to the package evidence only; it does not change the [strict source
ceiling](google-workspace-strict-support.md#authority-and-accounting). No live
HTTPS, release approval or default
activation is established; `original5` remains the package harness default.

## Historical evidence checkpoints (2026-11-30)

**15-tool HOST baseline: `d19011d92c40`; subsequent reviewed SOURCE-runtime
snapshot: Docs16 at `5b50eaccb8c2`.** These are distinct evidence boundaries,
not broad read/write support or a single combined acceptance run. The
[strict support table](../docs/google-workspace-strict-support.md) and
[support ledger](../verification/google-workspace-policy/support-ledger.json)
at `a0a6aff3c999` describe the earlier 15-tuple source snapshot: runtime checkpoint
`ae015c141977` added ten selected tuples to the five historical Tasks/Calendar
tuples. At that snapshot, 15 of 84 target-app IDs had constrained implementation
and 69 were deferred; 33 wider-service IDs were deferred and one auth ID excluded.
Those counts are not the subsequent Docs16, Drive17 or Sheets18 offline inventories. An
implemented ID does not imply all branches. Drive rename/description and Sheets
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
host audit. See the [Docs host checkpoints](#docs-host-and-oracle-checkpoints)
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


## Drive rename and description checkpoint

- **Source runtime (runtime worker report):** [521 maintained passes, including
  66 Drive cases, with zero offline-guard blocked events](../scratch/google-drive-metadata-runtime.md).
  The pinned tool and static discovery ran with synthetic final HTTPS. A validated
  GET precedes a PATCH to the same supplied file ID, including for a shortcut.
  The PATCH includes only requested non-null `name` and/or `description` (including
  empty strings). A lost PATCH response remains ambiguous and is not replayed.
- **Independent static source review:** `e811fce9c1e4` pins the reviewed Drive
  metadata source and the separate
  [`google_drive_metadata_acceptance_test.go`](../source/server/internal/server/google_drive_metadata_acceptance_test.go).
  `TestGoogleDriveMetadataHostAcceptance` wires all three cases into the shared
  host harness: shortcut-local success, GET failure, and ambiguous PATCH.
  The reviewer inspected the source and test wiring but did not execute the tests.
- **Host execution (parent session):** the parent actually ran the dedicated
  Drive host acceptance test with `-race`; it passed in **6.874s**. This was not
  a reviewer execution. The parent also reported normal and race passes for
  Drive plus historical SevenApp/Docs host acceptance. Neither result extends
  the installed package fixture.
- **Attempt oracle (parent session report):** all four isolated cases passed
  under both system and Homebrew Python. They check shortcut locality and body,
  unexpected method accounting, no PATCH after failed GET, and separate accounting
  for an attempted duplicate PATCH after an ambiguous result.

These are attributed source/host results. They are separate from the installed
package checkpoint below. Synthetic evidence does not establish real TLS,
Google authorization or provider behavior.

### Installed17 Drive package checkpoint

Checkpoint `02bdd4a82755` records independent normal and race reruns of the
explicit `sourcee811fce9c1e4` snapshot, pinned to Drive source `e811fce9c1e4`.
The fixture adds only `gdrive.drive_tools.update_drive_file` to the 16-name
policy; it does not replace reviewed `installed16` (`866be5dfcde8`) or the
`original5` default. This is retained checkpoint evidence, not a new installed
fixture run in this reconciliation.

- **Shell:** exact 17-name catalog, no tool dispatch. Owner close reaps the
  child, drains the generation and fences late calls and client close.
- **Direct:** synthetic final HTTPS exercises Drive GET then PATCH on the same
  supplied shortcut ID, GET 401 with no PATCH, and a reset after PATCH with an
  ambiguous result and no replay. A Tasks read after each case checks the
  cumulative attempt journal. The catalog check is not a dispatch test of all
  17 tools.
- **Missing grant:** omitting `https://www.googleapis.com/auth/drive.file`
  rejects MCP initialization under the immutable fixture policy in both modes.
  No reduced catalog or per-tool denial is demonstrated.

No Sheets add, live HTTPS, portable installation, release approval or default
activation is established.

## Sheets add-only checkpoint

- **Source `296248ffe9cf`:** the checkpoint reports 565 maintained offline passes,
  5 normal and 5 optimized preparation tests, and 11 focused policy/serializer
  passes. The tool accepts only `spreadsheet_id` and `sheet_name`; synthetic final
  HTTPS exercises the exact single `addSheet` request and matching response.
- **Host `692a71c430cd`:** `TestGoogleSheetsAddHostAcceptance` reports focused,
  non-skipped normal and race passes with synthetic Google responses, plus a
  separate static review with no blocker reported. It checks zero sends on
  denial, one send on approval, no replay after an ambiguous send and no sends
  after disconnect. Earlier host test inventories did not grow.
- **Package boundary:** reviewed `installed16` contains neither Drive metadata
  nor Sheets add. Reviewed `installed17` adds Drive metadata only. The Sheets
  package result comes from the separate `installed18` fixture below, not from
  the source or focused host tests.

These are attributed results, not reruns in this reconciliation. No clear, copy,
duplicate, values, live, release or default activation is established.

### Installed18 Sheets package checkpoint

Independent review `task_79197e6271d5eb7fdeec5c9046bbf60b` verified the relocated
fixture against manifest SHA-256
`4adf3e83359d9ac97135f04c33423a8ef97054d948eda1882f03644bd62d2912`. The
[package evidence note](../verification/google-workspace-package/private-host-acceptance.md#installed18-reviewed-offline-fixture)
records only the retained sequential installed normal and race passes. Shell
verified the exact 18-name catalog without dispatch. Direct synthetic final
HTTPS exercised one `addSheet` per accepted invocation, preserving Unicode and
surrounding whitespace; ambiguous response loss did not trigger replay. Missing
`https://www.googleapis.com/auth/spreadsheets` prevented MCP initialization in
both modes; this is not per-call missing-grant evidence.

The reviewer freshly passed 9 policy, 2 serializer and 44 MCP tests. A fresh
installed Go pass was unavailable offline: the isolated module cache lacked
required modules. An earlier launch failed with descriptors 0–6 rather than
the exact 0–5 required; later gates matched without weakening the check. The
cause is unknown. No live or `installed19` evidence, default activation, or
support-count change is claimed.

## Docs host and oracle checkpoints

These runs used the prepared runtime with synthetic credentials and final HTTPS,
not the installed bundle. They exercise one case-sensitive EDIT replacement,
not SUGGEST, tab targeting or other match modes. Normal/race values below are
Go package times for the stated selection, not counts of covered operations.

| Checkpoint | Normal | Race | Scope |
| --- | ---: | ---: | --- |
| [Initial host implementation](../scratch/google-docs-replace-host.md) | 5.350 s | 6.158 s | Focused Docs |
| Same checkpoint | 10.249 s | 11.195 s | Prior 15-case host test and separate Docs case, run together |
| [Initial independent host review](../scratch/google-docs-replace-host-review.md) | 5.285 s | 6.483 s | Focused Docs; 825 checkpointed hashes unchanged; action-journal limitation identified |
| [Attempt-oracle fix](../scratch/google-docs-host-oracle-fix.md) | 6.836 s | 6.119 s | Focused Docs |
| Same fix checkpoint | 5.560 s | 7.605 s | Prior 15-case test, run separately; its case inventory unchanged |
| [Final narrow review](../scratch/google-docs-host-final-review.md) | 5.156 s | 6.565 s | Focused Docs; no full 15-case rerun or reaudit |

All selections passed normal and race. The fix checkpoint preserved 848/848
prepared strict-copy, upstream and production-source file hashes. The final
review preserved 851/851 hashes (those 848 plus the fixture, regression and Go
acceptance test). These are frozen file comparisons, not a full venv audit.
The deterministic oracle regression reproduced a rejected duplicate hidden by
the old action journal. After the fix the duplicate yielded **2 attempts / 1
validated action**, and the subsequent invalid body **3 attempts / 1 action**.
The attempt journal records a fixed event before validation or duplicate
rejection, without dynamic request or credential data. The action journal still
means a validated synthetic action, not a successful response. This counts entry
into the final synthetic request, not failures before that seam or behavior of a
live peer.

## Historical five-tuple checkpoint — bounded package evidence (2026-11-29)

This section takes precedence over the historical one-tool ceiling below.
Checkpoint `fdc908353394` extends trusted `ToolSetPolicy` selection to the following
finite tuples; it does not activate them by default or approve a product inventory.
The factory validates explicit policy before dependency imports, constructs a fresh
`auth=None` app from the selected real patched callables, and resets task-local
policy on exit. Historical `ApprovedToolPolicy` and `TasksCreatePolicy` remain
separate capabilities, not implicit additions to the selection.

| Callable | Service/version | Decorator alias | Literal scope suffix | Branch | Discovery operation |
|---|---|---|---|---|---|
| `gtasks.tasks_tools.list_task_lists` | tasks/v1 | tasks_read | tasks.readonly | list | tasks.tasklists.list |
| `gtasks.tasks_tools.get_task_list` | tasks/v1 | tasks_read | tasks.readonly | list | tasks.tasklists.get |
| `gtasks.tasks_tools.manage_task_list` | tasks/v1 | tasks | tasks | create | tasks.tasklists.insert |
| `gcalendar.calendar_tools.list_calendars` | calendar/v3 | calendar_read | calendar.readonly | list | calendar.calendarList.list |
| `gcalendar.calendar_tools.manage_calendar` | calendar/v3 | calendar | calendar | create | calendar.calendars.insert |

Scope suffixes above have the exact prefix `https://www.googleapis.com/auth/`.
Policy membership, service/alias/version, branch and operation are independently
bound. Literal grants are checked before service construction: full Tasks/Calendar
grants do not substitute for the readonly spellings, nor do identity scopes approve
tools. HTTP metadata cannot manufacture trusted policy authority.

Independent [five-tuple rereview](../scratch/google-toolset-rereview.md) closes the
Calendar aggregate/schema and exact page-token encoding blockers: **219 maintained
runtime tests**, **18 reviewer probes**, **45 tracked historical policy tests** pass;
maintained preparation guards pass under normal/optimized Python, and maintained
runtime/reviewer runs record **zero blocked events**. These are recorded results,
not reruns for this documentation update. Broad evolving-worktree discovery was
**52 tests / 2 errors** in the separate untracked single-operation module; this is
not a claim that the whole dirty worktree is green.

Calendar create uses structural schema plus semantic preflight, not a promise
that every structurally valid document executes. Complete discovery ASCII-JSON
bodies at **16384 bytes** send once and **16385 bytes** reject before builder/send,
including mixed escapes/Unicode and installed ZoneInfo UTC/America/Los_Angeles.
Supplied fields are not dropped; deployment tzdata availability remains a gate.
List tokens round-trip exact decoded values through real discovery form encoding;
duplicate/injected credential or quota pairs reject, with the unchanged **32768**
URL limit budgeted before service construction. Independent HTTP-entry/wire-send
budgets, one-operation discovery facade, `num_retries=0`, no redirects/refresh,
post-connect liveness and cleanup invalidation remain. Covered 401/403/302 and SSL
failures do not replay. This is not atomic expiry/send, cross-invocation replay
protection, recall of remote effects, or certainty after an ambiguous post-send failure.

### Package static and interpreter evidence — separate from tool composition

Checkpoint `5dba109cfed7` and the independent
[inspector rereview](../scratch/google-package-inspector-rereview.md) record
**38/38 host tests** and exact pinned-input
`PASS_STATIC_ARCHIVE_RECORD_METADATA_CLOSURE_ONLY`: **89 wheels**, **148 active /
451 inactive** metadata declarations; runtime **1861 members / 479 exclusions /
8 materialized aliases**, yielding **1382 files / 40647024 bytes**; dependencies
**6475 files / 176049284 bytes**. Manifest SHA-256 is
`f2d2c41ecb32c57bbd4da0598e0e51df10a77fddddea0639902519db61cc3b3f`;
all **91 original-input entries** (manifest, wheels, interpreter archive) retain
sizes/hashes. Unsupported metadata revisions/duplicate Requires-Python reject;
excluded aliases never materialize or alter retained targets. Static rereview
used no export, target execution, installer, resolver or network. This is not
exhaustive metadata-schema, concurrent-output hardening or authenticity acceptance.

The independent [runtime-isolation review](../scratch/google-package-runtime-isolation-review.md)
separately records `PASS_SYSTEM_CONTROLS_VERSION_STDLIB_RELOCATION_UNCHANGED_RUNTIME`
in `scratch/google-package-runtime-isolation-fix-rl62jgjl/evidence.json`. It
supersedes the earlier restrictive-profile abort **only for this interpreter
check**: Python **3.13.9 arm64, regular GIL**, selected native stdlib smoke imports,
actual directory-rename relocation and **1382-file** source/copy hash-mode equality.
No dependency/application imports or wheel native loads were exercised. Exact
positive system controls and existing-file read/write plus IPv4/IPv6 loopback
connect/send EPERM denials precede target execution and repeat after relocation.
The profile permits literal `/`, not recursive root reads; target uses `-I -S -B`,
a four-key scrubbed environment and an owned fresh runtime/home. The non-optimized
trusted host harness and exact reviewed policy remain prerequisites. Allow-default
metadata/IPC, trusted OS trees and stdout/stderr remain: not a hostile-code sandbox
or exhaustive native image/provenance/minimum-OS acceptance.

Root metadata remains **project 2.7.1 / editable lock 2.4.2**; matching audited root
requirements do not establish frozen-lock consistency. License candidates are not
legal clearance: `fastmcp-slim` and `py-key-value-aio` lack embedded license files
(despite Apache-2.0 metadata); complete notices, native licensing and redistribution
review remain open. See [root audit](../scratch/google-package-root-consistency.md)
and [input/license evidence](../scratch/google-package-real-input-validation.md).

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
live acceptance and release/default activation remain gated. Release licensing remains a gate. Five-tool factory HTTP/discovery probes are not the full
production host/admission/resource composition with all five tools: that composition
is untested. Earlier one-tool Go/client normal/race evidence remains valid only for
its original fixture. No broad seven-app support, ordinary full upstream startup,
full bundle, live Google, human scope approval, verification/assessment, release or
default activation follows. Current UID/root and trusted Python remain authority
boundaries; the interpreter controls do not sandbox the application.

## Historical bounded application evidence

The following 2026-11-28 evidence is retained for its original one-tool host/client
composition, not the current implementation ceiling. No tests, shared runtime,
network, installs or commits were used for this docs-only reconciliation.

<a id="current-bounded-resourceapplication-checkpoint-2026-11-28"></a>

## Historical bounded resource/application checkpoint (2026-11-28)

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

### Completed contract and concurrency slices (2026-11-28)

`scratch/google-contract-closure.md` and its independent review record **53
maintained strict passes**, **4 preparation + 4 optimized preparation passes**,
and zero covered audit/sentinel attempts. Independent reruns passed the same
matrix. Standalone cold import/lifespan passed with exactly **one permitted
urllib3 IPv6 `::1:0` capability bind** and no forbidden events; cold `--tests`
also passed 53 current-source tests. That warm phase disables entry profiling
and does not recheck the cold forbidden list after pytest; it is **not** an
independent whole-warm-phase zero-forbidden-attempt attestation. The maintained
suite separately accounts for its covered hooks/sentinels, including caught
exceptions. Six real factory/admission/tool pipeline outcomes (success, 401,
403, 500, invalid JSON and transport error) each make exactly one fake resource
request, without refresh/replay; protocol/argument rejection makes none.
Persistence, independent-login and refresh exclusion is closed only for this
trusted one-tool factory under the existing guards, not all upstream code, an
OS/native sandbox, durable restart or heap erasure. The parent marked the Phase 1
subtask done for that bounded factory; this documentation changes no checkboxes.

`scratch/google-concurrency-closure.md` and its review establish bounded real
store/Manager interleavings: the lock remains held across an outstanding issuer
response and peer Disconnect returns ErrBusy. A late successful response after
cancellation withholds the token and preserves payload and revision; joining
releases the lock. A barrier after actual refresh return/unlock but before
Manager admission allows logout and synthetic store-level reconnect; stale
publication/admission is rejected without resurrection or overwriting reconnect.
This is not browser reconnect or disconnect overtaking a held refresh lock.
Captured catalog handles reject established generation or caller cancellation
before Close, while still registered, with no new admission or network dispatch.
Caller-only cancellation now has explicit live-generation assertions before and
after the rejected call; it is not in-flight cancellation-race coverage.

After those assertions were added, the parent independently ran, offline from
`source/server` with `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local`:

```sh
go test -race ./internal/hostsvc/credentials ./internal/mcp_host -count=1 -timeout=90s
go vet ./internal/hostsvc/credentials ./internal/mcp_host
```

Full-package race PASS: credentials **19.714s**, mcp_host **7.297s**; vet exit
**0**. The independent Go review was a **static pass**; its runtime attempt
failed at the guessed `/opt/homebrew/bin/go` path before tests launched. Parent
execution supplies runtime evidence, not an independently passing reviewer run.

The earlier ready-disconnect-pending checkpoint is superseded by
`scratch/google-ready-disconnect.md` and its independent review: **PASS for
bounded offline fresh-ready disconnect coverage**. A reconstructed owner starts a
fresh ready generation, captures its current handle and successfully calls it
through the strict permission/tool loop, with positive current-revision admission.
Actual client `DisconnectGoogle` then requires `LocalRemoved`, disconnected/nonready
status, an empty catalog and generation-artifact drain within five seconds
(`transport.lock` alone allowed), without closing that owner to induce drain.
The backend is a logged-out empty-payload tombstone with a changed revision; both
the formerly active and tombstone revisions reject admission. Retrying the
formerly working handle and reconnect-stale handle errors, with unchanged exact
`ACCESS_SENTINEL\nACCESS_ROTATED\nACCESS_SENTINEL\n` journal and one total issuer
refresh: no resource or refresh replay.

The parent marked Phase 3 lifecycle tests done only for bounded one-tool offline
coverage, as Phase 1 contract closure is only for the trusted one-tool factory;
neither closes full inventory/product/live acceptance. Phase 3 upstream activation
remains blocked. Phase 6 human scope approval and deployment-based assessment
remain blocked. The next prerequisite is human selection of supported features
and exact upfront scopes, genuine registration, and explicit authorization for
future additional installs/native/live work; assessment also needs actual
deployment/provider data flows. This one-tool checkpoint used the existing venv
rather than an installed-wheel runtime. The later installed fixtures above are
separate and do not demonstrate production packaging or installation.
User-approved **option 2 only** [upstream packaging validation](../verification/google-workspace-upstream/packaging.md)
built, offline-installed with existing dependencies and statically verified the
unchanged upstream 2.7.1 wheel on Darwin arm64. Independent review passed **101
wheel RECORD rows** and offline `uv pip check` (**110 packages, all compatible**).
This supersedes the historical missing-setuptools/wheel failure only for that
bounded upstream artifact. Scopes remain unapproved; release packaging/activation
and live gates remain blocked. Post-list atomic registration exclusion remains **unproven**;
canceled handles fail, but the generic transient visibility gap is neither a new
demonstrated security bypass nor solved. No production semantics/defaults changed.
Native/live/release and broader lifecycle gates remain open.

Recorded earlier evidence (not rerun for this documentation update):

- `scratch/google-resource-server-rereview.md`: unsuppressed cold bootstrap and
  current-source strict regressions independently passed, **48 tests historically**
  (superseded by the 53-pass contract closure above). Guards start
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

**Bounded integrated client evidence independently re-reviewed: PASS with bounded
caveats** (`scratch/google-client-acceptance-rereview.md`); no new blocking
harness/security defect found. The earlier “not yet one integrated client OAuth-to-tool flow” claim is
superseded by `scratch/google-client-acceptance.md` (latest gap-closure section),
`source/server/internal/server/google_acceptance_test.go` and
`verification/google-workspace-private/acceptance_fixture.py`. Actual loopback
client Connect and synthetic OAuth callback/exchange replace an isolated
coordinated-store tombstone. Connect alone does not activate tools; trusted
explicit StartPrivateTools uses the strict factory/owned launcher and discovers
exactly one approved Tasks tool. Strict agent tool-loop denial leaves the resource
journal empty; approval executes the real patched tool against synthetic HTTP.

Active admission refresh uses distinct access/refresh tokens and commits a new
revision. The old bound generation rejects that revision without resource replay
and drains; only explicit restart admits the rotated token. Restart means
in-process lifecycle/store-wrapper reconstruction over the retained **memory**
backend and coordination root, not durable native/process restart. Cached handles
also fail after reconnect/disconnect. A deterministic barrier before the actual
tools/list response proves cancellation/drain, not atomic post-list/pre-publication
exclusion. Ready-child exit removes readiness/catalog with bounded observed
no-restart, followed by explicit restart. A separate client-only OAuth-stream Close
cancels browser/callback work without first closing the host owner. FIFO cleanup
uses nonblocking polling, cancellation and bounded startup joining, with focused
canceled/bootstrap-failed/expired-wait regression coverage. Four prepared-artifact
byte checks and import/runtime network/write/auth-fallback guards remain active;
only an exact append-only synthetic resource-journal path is additionally allowed.

Recorded final commands (not rerun here), sequentially from `source/server`:

```sh
export GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local
export CERCANO_PRIVATE_UPSTREAM_PYTHON=/Users/bryancostanich/git_repos/cercano-ai/Cercano/.google-workspace-oauth/scratch/google-upstream-runtime/venv/bin/python
go test ./internal/server -run '^TestGoogle(ClientAcceptance|AcceptanceFIFOCleanup|AcceptanceClientClose)$' -count=1 -timeout=90s
go test -race ./internal/server -run '^TestGoogle(ClientAcceptance|AcceptanceFIFOCleanup|AcceptanceClientClose)$' -count=1 -timeout=90s
```

Latest independent fresh-ready disconnect review results
(`scratch/google-ready-disconnect-review.md`), using exactly the commands and
environment above: normal PASS **14.145s** (command 16.393s), race PASS **15.000s**
(command 18.357s). These supersede the historical 12.323s/14.537s re-review and
12.214s/13.652s passes for current coverage. The implementation report records an
initial pre-disconnect harness setup failure (15.824s), corrected by reconstructing
the owner with sentinel arguments, then normal 13.884s/race 17.039s passes; no
production disconnect bug was reproduced or production fix made. Race success
covers exercised paths only. Parent also reported offline `go vet ./internal/server` exit 0
from `source/server`; this docs-only update did not rerun it. No broad suite is claimed.

Rereview qualifications: refresh-triggered cleanup is asynchronous; explicit
`oldLifecycle.Close()` establishes owner drainage before B, not an immediate
post-refresh registry/root-drained assertion. Not every synchronous Close has a
local timeout; the five-second join reports failure and the 90-second Go timeout
is the final process bound. Ready-child exit checks do not assert numeric exit
status 94 or long-duration absence of respawn. Historically the post-disconnect
handle was already stale after reconnect; that coverage limitation is superseded
by the independently working fresh-ready handle regression above. That regression
proves eventual bounded artifact cleanup, not an independent process-table check,
in-flight resource cancellation, physical send linearization or outstanding
issuer-response/disconnect publication interleavings.
Issuer fakes are not complete authorization-code/PKCE input validators; artifact
comparisons/pins are not a full dependency/provenance audit. Client-only Close
proves pending login cleanup, not cancellation of explicit host StartPrivateTools.
Post-list atomic exclusion remains unproven (not an established security bypass).
The bounded issuer-response/lock, cancellation and post-unlock admission cases
are now covered above; exhaustive interleavings remain unproven. The historical intermittent startup failure's root cause remains
unknown; later passes do not establish it fixed. Native/bootstrap/keychain,
durable process restart, other platforms, packaging, live Google, product/tool
inventory approval and default activation remain outside this bounded evidence.
These tests do not establish full Phase 5 or packaged release startup. Earlier fresh-test-app-only composition is superseded by the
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

## Earlier scope and verdict

Credential coordination, identity/lifecycle, generic authenticated HTTP MCP, and
credential-free account RPC/UI slices are implemented. This is **not a usable
Workspace tool integration or release acceptance**. Production Google resolver /
session wiring remain absent. Reviewed private transport/metadata/launcher foundations
and production-host synthetic integration pass; the experimental strict real Tasks
sample patch passes bounded direct-tool tests and single-sample MCP composition
normally and under race, independently reviewed in
`scratch/google-final-composition-review.md`, not full upstream resource-server
startup, production application composition or approved tools-inventory acceptance. Actual
pinned upstream code has now executed with mocked Google boundaries: imports and
27 baseline tests pass; strict contract probes report 11 failures and 3 passes.
No live account, native keychain, browser or Workspace API acceptance was performed.
User-authorized project-local Python dependencies were provisioned; no system-wide
installation, push or landing is claimed.

Independent coordination and HTTP reviews and their regression fixes are recorded
in the limitations ledger. The final bounded RPC/UI source review found no blocking
defect. It checked empty credential-free requests, fixed server failure copy,
modal cancellation / stale-attempt rejection, pre-Connect topology guards and
explicit disabled-tools messaging. An earlier reviewer was stopped without a
verdict; its partial execution is not counted as a completed review.

Review limitations: unary client wrappers and initial Connect failures can return
raw transport errors. The current UI replaces these with generic copy, and no UI
credential leak was demonstrated; future callers must not assume all wrapper
errors are sanitized. Loopback does not prove physical same-desktop execution or
exclude forwarding/containers. Additive protocol shape was inspected, but
old-server interoperability and baseline/generated compatibility were not
independently exercised by the final reviewer. Successful lifecycle setup-action
provenance was not fully traced in that bounded review.

## Fresh verification after restart

All commands used `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local` on Darwin.

From `source/server`:

```text
go test -race ./internal/googleworkspace ./internal/hostsvc/credentials ./internal/secrets ./internal/filelock ./internal/mcp_host ./pkg/config -count=1 -timeout=90s
PASS: all six packages.

go test -race ./internal/server ./pkg/agentclient ./internal/mcp ./cmd/cercano -run 'Google|ProductionComposition|RetainedWorkScope|CoexistenceOrdinaryPaths' -count=1 -timeout=90s
PASS: server, agentclient and cmd/cercano; internal/mcp had no matching tests.

go test ./pkg/agentclient ./internal/mcp -count=1 -timeout=90s
PASS: both complete package suites.

go vet ./internal/googleworkspace ./internal/hostsvc/credentials ./internal/secrets ./internal/filelock ./internal/mcp_host ./pkg/config ./internal/server ./internal/mcp ./pkg/proto
PASS.
```

From `source/clients/cli`:

```text
go test -race ./internal/ui -run 'Google|Settings|Account' -count=1 -timeout=90s
PASS.
go vet ./internal/ui
PASS.
```

The Google settings regression was reproduced and fixed without weakening the
existing tests: permission selection remains first, the shorter Google account
label fits narrow layouts, and new coverage includes widths 30, 36 and 40.

Earlier `go vet ./pkg/agentclient` reported three lock-copy warnings in
`attachment_test.go:143`, `cloud_reauthentication_test.go:135` and
`tasks_test.go:85`. Delegated git inspection confirmed all three files exist and
are unchanged versus pre-UI HEAD `282d9584a7a76449e5199b900b34b77795312383`.
This is not a claim that the entire repository passes vet or tests.

## Pinned upstream runtime/probes — 2026-11-28

The earlier missing-dependency/runtime-not-executed state is superseded. The
[durable harness README](../verification/google-workspace-upstream/README.md)
contains exact public-source/Python artifact pins, frozen provisioning commands,
guard boundaries and interpretation. CPython 3.13.9 / uv 0.9.13 use unchanged
upstream `6df4ad5a9fd1209f1e946c12cdffa64226b5f694` and its committed `uv.lock`
(blob `0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5`). Source-only frozen offline
sync with `--no-install-project` succeeds. **Historical:** the project-install
attempt failed offline because setuptools/wheel build requirements were not cached;
wheel/build readiness was not established at that checkpoint. The current
[option-2 packaging result](../verification/google-workspace-upstream/packaging.md)
supersedes that failure only for unchanged upstream, not strict-adapter runtime
or release acceptance.

Recorded commands from the repository root (not rerun for this documentation update):

```sh
bash verification/google-workspace-upstream/run-offline.sh guard-check # exit 97, expected one DNS denial
bash verification/google-workspace-upstream/run-offline.sh imports     # exit 0, seven imports
bash verification/google-workspace-upstream/run-offline.sh tests       # exit 0, 27 passed
bash verification/google-workspace-upstream/run-offline.sh contracts   # exit 1, 11 failed / 3 passed
```

Imports, baseline and contracts each report zero guard-blocked events; contracts
have no setup errors. Actual upstream code runs with mocked identity, service and
store boundaries, not live Google or integrated Cercano/upstream HTTP. Failures
cover fabricated grants, synthesized/sliding expiry, JWT delegation, proxy refresh
recovery, raw expiry fallback and session-only scope fallback. Direct-helper
probes do not prove request-route reachability; JWT delegation does not prove JWT
acceptance. Passing controls cover invalid identity, closed provider and raw
non-refreshable/no-store conversion without proxy mappings. No whole-system
persistence, login/refresh, replay or lifecycle guarantee follows. The audit hook
is a bounded Python guard, not a native-code sandbox. Bounded independent review completed with sequential reruns: 27 baseline tests
passed, contracts had 11 failures / 3 passes, guard-check exited 97, and seven
imports passed. No blocking harness defect was found for sequential use. The
11 failures are overlapping probes, not 11 independent vulnerabilities. Missing
authoritative grant/expiry attestation does not prove live expired Google tokens
are accepted. Installed dependency files/hashes were not independently revalidated;
shared pytest basetemp requires sequential-only runs. See
`scratch/google-upstream-review.md` for the review and its limits. Ignored detailed reports: `scratch/google-upstream-runtime.md`
and `scratch/google-upstream-contract.md`.

## New admission and private-transport evidence — 2026-11-28

These are recorded results, not commands rerun during this documentation update.
The user approved continued trust-boundary work. The selected implementation is
trusted host issuance metadata with the exact request over an owned local HTTP
channel using an inherited, host-prebound Unix listener. No diagnostic tokeninfo
production authority or new signing service is selected. See the brief
[selected implementation record](google-workspace-integration-limitations.md#selected-implementation-record-and-new-bounded-evidence-2026-11-28)
for authority and residual boundaries; this records evidence, not a spec/plan change.

- Coordinated immutable admission snapshots are implemented at `e16e4266e3a8`;
  expiry-origin fix `6c5a303ad48f` preserves the pre-exchange time anchor and
  rejects lifetime consumed by token/identity latency. Independent review found
  no other blocking admission/expiry finding, but reproduced `%d`/`%f` raw
  synthetic credential leakage. The parent reproduced that finding, fixed an
  unconditional `fmt.Formatter`, and reported fresh passing
  `go test -race ./internal/googleworkspace ./internal/hostsvc/credentials`.
  Formatting protection does not protect deliberate accessor/reflection extraction.
- The separate actual FastMCP 4.1.4 / uvicorn 0.44.0 synthetic probe on macOS
  passed over a Go-prebound inherited AF_UNIX listener (0700 current-UID-owned
  directory, 0600 socket). Real HTTP MCP initialize/initialized/list/call/DELETE
  delivered checked request-local metadata to the synthetic tool; deleted session
  returned 404. Missing/duplicate/body-mismatch metadata was rejected before MCP.
- Owner-control EOF closed child/listener; child death left no listener; EOF during
  delayed startup and invalid bootstrap FD produced no readiness. No synthetic
  bearer appeared in child output. Final local-only combined command exited 0;
  child reported zero unexpected guard blocks. Separate controls denied AF_INET,
  DNS and subprocess. The connected socketpair experiment failed with EINVAL at
  uvicorn's listener API, not a general impossibility result.

The probe used CPython 3.13.9 and imported no Workspace startup/provider/tools;
no Google calls, real credentials or native keychain were used. The durable
upstream runner/guard was unchanged. This proves pinned-runtime transport
feasibility, **not real Workspace acceptance** or a complete strict metadata gate.
Actual host SIGKILL, application disconnect/reconnect races, sustained SSE/load,
Linux runtime and Windows were not tested. The synthetic marker is not a
validated identity/grants/expiry/revision/generation envelope.

Authority remains the trusted desktop current UID/root boundary, not isolation
from same-UID malware/root or an OS/native-code sandbox. Owner EOF observation
is asynchronous; already-admitted work can execute. Neither local admission nor
channel closure guarantees immediate Google revocation or rollback. Actual
OAuth response grants/lifetime and exact-token provenance are the authority;
requested scopes or UserInfo success alone are not substitutes. No new default
scopes are introduced.

Evidence: `scratch/google-token-authority-research.md`,
`scratch/google-trust-boundary-review.md`, `scratch/google-private-http-probe.md`
(including exact reproduction commands and artifact hashes), and
`scratch/google-admission-review.md` (earlier failing probe and independent test
commands). The Formatter correction and fresh race pass above are parent-reported
superseding evidence, not results claimed by the earlier review.

## Earlier reviewed foundation evidence — superseded by current checkpoint

Recorded reports (not rerun in this docs-only update) now establish:

- Private transport `859123214639`: bounded owned-child supervision and exact
  request transport. Root/generation/socket continuity, replacement-preserving
  cleanup and casefold-safe protocol-only headers correct the review findings;
  focused permanent race re-review found no blocker. Validation is **not atomic**
  with pathname connect/unlink; same-UID/root namespace races, replace-and-restore
  and inode reuse remain excluded from guarantees. This is no same-UID sandbox.
- Metadata/launcher `bf28e21fd12c`: exact token/body/header and trusted
  identity/grants/original-expiry/revision/generation/nonce binding, bounded replay,
  use-time checks and request revocation. Fresh `AdmitAccess` is a caller duty,
  not something successful encoding proves. The earlier token-lifetime and numeric
  formatting issues are corrected, not open findings.
- The metadata review's plain reused-worker reproduction does not model installed
  MCP **2.3.0** per-message context propagation. Actual stateful FastMCP 4.1.4 /
  uvicorn 0.44.0 tests now durably prove three distinct current-request admissions
  (bearer hash, grants, issued-at, nonce and object identity), with prior objects
  revoked/token-cleared. Detached/background/SSE/reconnect paths are not accepted.
- Launcher failure regressions now require nonzero failure, no inappropriate
  READY and exactly `private launcher failed` rather than a bootstrap traceback.
  Secret-bearing startup/factory/cancellation/shutdown cases and FD cleanup pass.
  Arbitrary trusted factory output and pre-boundary failures are not sanitized.
- Actual `StartOwnedPrivateHTTP` + SDK MCP initialize/discovery/tools + coordinated
  memory-store `Manager.AdmitAccess` + encoder + production Python admission and
  launcher passed **normal and race** host integration. Tests prove distinct fresh
  request authority, no replay of the MCP mutation error, mocked refresh revision
  fencing/disconnect denial and close/startup cancellation. The root is canonical
  per-user `EvalSymlinks(os.TempDir())` + `MkdirTemp`, accepted by unchanged
  production `NewPrivateAuthority`. The original home ACL still rejects: no
  authority relaxation, `/tmp` fallback or native-keychain acceptance occurred.
  Timed delayed startup is not proof of a particular lifespan interleaving; the
  MCP error case is not a connection-drop test.
- Parent fresh race suites passed for `./internal/googleworkspace`,
  `./internal/hostsvc/credentials`, `./internal/mcp_host`, `./internal/filelock`
  **with both** `CERCANO_PRIVATE_HOST_PYTHON` and
  `CERCANO_PRIVATE_METADATA_PYTHON` pointing at the existing venv Python. Runs
  without those opt-ins can skip Python integration and are not equivalent proof.
- The experimental real Tasks `list_task_lists` direct-tool patch passes **30
  guarded cases normally**, plus **4 preparation tests normally and the same 4
  under `-O`**, as recorded in the fixes report. The parent additionally reports
  the **30 guarded cases passing under `-O`**; this docs-only update did not rerun them.
  Fixes verify pinned archive/tree/blob provenance before destination mutation,
  replace optimization-removable assertions, restrict the exact Tasks GET
  destination, disable redirect/refresh fallback, and return fixed 401/403
  credential-unavailable copy without login advice. Bounded single Tasks sample
  MCP composition also passes normally and under race, independently reviewed in
  `scratch/google-final-composition-review.md`. This is not full upstream
  resource-server startup, production application composition, approved tool
  inventory or release readiness.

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

The selected design remains private local host issuance metadata, not an auth
broker/tokeninfo authority or signing service. See the
[complete current foundation record](google-workspace-integration-limitations.md#selected-implementation-record-and-new-bounded-evidence-2026-11-28).
Evidence read: `scratch/google-private-transport-{implementation,review,fixes,rereview}.md`,
`google-private-metadata-review.md`, `google-private-launcher-{review,fixes}.md`,
`google-private-host-integration.md`, and `google-strict-adaptation-{review,fixes}.md`
(all report names under `scratch/`). Earlier feasibility-marker paragraphs above
are historical, not the limit of the now implemented metadata receiver.

## Earlier remaining-gate record (read with current checkpoint)

- Historical unchanged pinned-source probes still fail the strict actual-grant/
  expiry and exclusive token-ownership contract: 11 failed / 3 passed, unchanged.
  These are unchanged-source results, not results for the experimental patch.
- Reviewed private foundations establish bounded exact-request metadata,
  generation/revision/session, replay and lifetime enforcement with synthetic
  production-host evidence. Full upstream startup and reachable-route exclusion
  of OAuth/storage/signing/refresh fallbacks remain unaccepted. The bounded single
  Tasks sample composition PASS does not establish full upstream resource-server
  startup or production application composition.
  Fail closed until that broader acceptance is established.
- Packaged installation and broader lifecycle/persistence contracts remain
  outstanding; bounded independent harness review is complete, not acceptance.
- Production Google-to-MCP identity/revision/session binding and complete
  client-to-Google-to-Workspace lifecycle acceptance remain incomplete.
- The complete supported-feature/scope inventory remains unapproved/incomplete;
  genuine registration, Google release requirements and separate live acceptance
  authorization are still required.
- Darwin mock/filesystem evidence is not native-keychain acceptance; Linux has
  compile evidence only, and unsupported Windows coordination fails closed.

See [limitations](google-workspace-integration-limitations.md),
[upstream audit](google-workspace-phase1-audit.md), and
[setup boundaries](google-workspace-setup.md).
