# Private Google request admission core (version 1)

## Current offline evidence ceiling

The reviewed Drive metadata source and dedicated host test are pinned at
`e811fce9c1e4`. Only opt-in rename and/or description on the supplied file ID
(`gdrive.drive_tools.update_drive_file`) is selected. See the [Drive evidence
checkpoint](../../../../docs/google-workspace-offline-verification.md#drive-rename-and-description-checkpoint)
for the independent static source review and the parent’s separate `-race` run
(6.874s), not a reviewer execution.

The [Sheets add-only checkpoint](../../../../docs/google-workspace-offline-verification.md#sheets-add-only-checkpoint) adds explicitly selected
`gsheets.sheets_tools.create_sheet` (source `296248ffe9cf`, synthetic host
`692a71c430cd`): exactly `spreadsheet_id` and `sheet_name`, one `addSheet` request,
and no clear, copy, duplicate or values support. The offline ceiling is
**18 constrained offline / 66 deferred target app / 33 deferred wider service /
1 excluded auth** IDs. The separate reviewed `installed16` fixture (`866be5dfcde8`)
includes neither Drive metadata nor Sheets add. The [reviewed `installed17` fixture](../../../../docs/google-workspace-offline-verification.md#installed17-drive-package-checkpoint)
at `02bdd4a82755` adds Drive metadata only: shell verifies the exact 17-tool
catalog and cleanup without dispatch; direct exercises Drive GET/PATCH through
synthetic final HTTPS. Without `drive.file`, initialization fails in both modes
before tools are available, not as a per-tool denial. Neither installed fixture
includes Sheets add. No live HTTPS, release approval or default
activation is established; `original5` remains the package harness default.

## Historical evidence checkpoints (2026-11-30)

**15-tool HOST baseline: `d19011d92c40`; subsequent reviewed SOURCE-runtime
snapshot: Docs16 at `5b50eaccb8c2`.** These are distinct evidence boundaries,
not broad read/write support or a single combined acceptance run. The
[strict support table](../../../../docs/google-workspace-strict-support.md) and
[support ledger](../../../../verification/google-workspace-policy/support-ledger.json)
at `a0a6aff3c999` describe the earlier 15-tuple source snapshot: runtime checkpoint
`ae015c141977` added ten selected tuples to the five historical Tasks/Calendar
tuples. At that snapshot, 15 of 84 target-app IDs had constrained implementation
and 69 were deferred; 33 wider-service IDs were deferred and one auth ID excluded.
Those counts are not the subsequent Docs16, Drive17 or Sheets18 offline inventories. An
implemented ID does not imply all branches. Drive rename/description and Sheets
values (`read_sheet_values`, including response-dependent error enrichment) were
not in either historical snapshot.

The [reviewed host checkpoint](../../../../scratch/google-seven-app-host-review.md)
`d19011d92c40` covers all 15 tuples through real client/Lifecycle/private transport
with synthetic issuer/browser/credentials and final HTTPS: denial causes no
resource action, approved dispatch journals one action, ambiguous failures do not
replay, and disconnect drains/fences retained handles. Thus older statements that
five-tool host composition is untested are **historical**, superseded by this named 15-tool
host baseline. This is not production catalog, OS-keychain, package or live acceptance.
Expanded reconnect/new-generation and wider lifecycle cases remain missing.
MIME enforcement exists, but the host fixture reuses the production MIME validator;
it is not an independent oracle for every MIME/header constraint.

**Historical pre-timezone-fix failure:** [runtime completion](../../../../scratch/google-seven-app-runtime-completion.md)
recorded 403 runtime passes under a scratch timezone-contained launcher. The
[preparation correction](../../../../scratch/google-seven-app-preparation-fix.md)
recorded 63 unit passes but the then-maintained launcher exited **97** despite
403 runtime passes, with six blocked timezone-file accesses. This failed run is
retained as historical evidence, not the maintained launcher's later result.
The [timezone launcher fix](../../../../scratch/google-timezone-launcher-fix.md)
subsequently records actual maintained-shell 403-pass/0-guard runs, including
clean and poisoned inherited timezone regression cases.

**Subsequent SOURCE-runtime review — Docs16 at `5b50eaccb8c2`:** the
[Docs replacement review](../../../../scratch/google-docs-replace-review.md)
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
[real-bundle review](../../../../scratch/google-package-real-bundle-review.md) records
`PASS_DISCOVERY_ONLY` for the pinned `fdc908353394` five-tool snapshot on Darwin
arm64 / CPython 3.13.9. This supersedes older absolute claims of no strict source
export/assembly/discovery evidence, but not full installed/application acceptance.
The [final builder review](../../../../scratch/google-packaged-runtime-final-review.md)
records **PASS for static builder verification** at `368cf2da9e04`: the actual
retained **8,258-member assembly plus manifest** passes the unchanged production
builder in fresh canonical fixtures. This supersedes the
[builder rereview](../../../../scratch/google-packaged-runtime-builder-rereview.md)
distribution-metadata admission blocker, not its retained historical failure.
Static admission is not production wiring, startup, provenance authentication or
lifetime/atomic launch protection.

The [corrected host review](../../../../scratch/google-package-private-host-corrected-review.md)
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
host test (`bca0b6c0b266`) and [initial host review](../../../../scratch/google-docs-replace-host-review.md)
covered the real permission loop with a synthetic final HTTPS connection. The
initial action journal could miss a rejected replay. The
[oracle fix](../../../../scratch/google-docs-host-oracle-fix.md) (`f9e27fba09ed`) records
attempts before validation, separately from validated actions; the
[final narrow review](../../../../scratch/google-docs-host-final-review.md) passed. Denial
produced zero attempts/actions, approved success and ambiguous post-send loss
produced one each (loss returned an error), and post-disconnect retained handles
added none. This supplements the 15-tool host baseline; it is not a new full
host audit. See the [Docs host checkpoints](../../../../docs/google-workspace-offline-verification.md#docs-host-and-oracle-checkpoints)
for the normal/race runs and frozen boundaries.

**Reviewed `installed16` offline fixture — `866be5dfcde8`.** The
[independent review](../../../../scratch/google-package-sixteen-host-review.md) passed on
Darwin/arm64 using the explicit anchored `source5b50eaccb8c2` bundle. Shell ran
the unchanged launcher, checked exact MCP catalog names, and closed/reaped the
stateless owner with generation drain and post-close admission fencing. It did
not dispatch the operations or demonstrate a successful MCP DELETE. Direct ran
one literal per tool across seven services, plus Docs terminal 401 and ambiguous
reset, with only the final HTTPS connection synthetic. Both modes rejected MCP
initialization with a reduced grant; neither proves per-tool missing-grant
rejection. Normal and race each passed shell and direct; the separate suites
passed 3 focused oracle tests and 53 package tests. See the
[installed16 ledger](../../../../verification/google-workspace-package/private-host-acceptance.md#installed16-reviewed-offline-fixture)
for the exact counts, pin, attempt and Gmail oracles, and reproduction limits.

The [maintained `original5` promotion review](../../../../scratch/google-package-private-host-promotion-review.md)
passed within its trusted-fixture scope (retained installed runs, not a fresh
installed rerun by that reviewer). The earlier
[registry-ownership finding](../../../../scratch/google-packaged-composition-review.md)
was resolved within the [final composition review](../../../../scratch/google-packaged-composition-final-review.md)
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

[Exact Phase 6–9 status recommendations](../../../../scratch/google-plan-status-reconciliation.md)
are advisory only. **The older checkpoints below retain their historical evidence
and limits; where they say fixes are underway, five is the current source ceiling,
or no strict assembly/host evidence exists, read them as dated historical claims,
not a contradiction of the bounded updates above.** No broad phase completion follows.


This directory implements private admission and a **trusted inherited-listener
launcher**, plus an **unactivated experimental upstream adaptation** described
below. The admission core and launcher perform no Workspace imports, Google
calls, login, refresh, credential storage or general TCP listening.
Unsigned metadata is authoritative only inside the host-owned current-UID/root
private channel; this is not isolation against malicious same-UID code.

## Historical five-tuple bounded checkpoint (2026-11-29)

The historical one-tool implementation ceiling below is superseded by
`fdc908353394`: explicit trusted `ToolSetPolicy` selects only five exact
Tasks/Calendar tuples: `list_task_lists` → tasks.tasklists.list,
`get_task_list` → tasks.tasklists.get, `manage_task_list(action="create")` →
tasks.tasklists.insert (Tasks v1); `list_calendars` → calendar.calendarList.list,
`manage_calendar(action="create")` → calendar.calendars.insert (Calendar v3).
See the [exact callable/alias/grant/branch table and evidence](../../../../docs/google-workspace-offline-verification.md#historical-five-tuple-checkpoint--bounded-package-evidence-2026-11-29).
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

The independent [dependency-runtime review](../../../../scratch/google-package-dependency-runtime-review.md)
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

The static service descriptor has an independent [static review](../../../../scratch/google-single-operation-review.md)
that found operation-closure and MIME-validation gaps despite **8 passing tests**.
Fixes are underway; no fix result or integration acceptance is established here.
The extension remains inactive/unaccepted, and broad runtime work remains unaccepted.
Neither expands the reviewed five-tuple ceiling or establishes broad seven-app
support. Application behavior, strict source/export identity, full real bundle
assembly/verification and **full Phase 9** remain unaccepted; production
composition, genuine registration, human scopes, Google verification/assessment,
live acceptance and release/default activation remain gated. No tests, shared
runtime, network, installs or commits were used for this docs-only reconciliation.

## Experimental pinned upstream sample

`patches/upstream_strict.patch`, `upstream_strict.py`, and `upstream_prepare.py`
maintain a narrow adaptation of upstream revision
`6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. Preparation checks committed source
provenance and exports a separate scratch copy; the canonical checkout stays
unchanged. Explicit trusted policy selects the bounded five-tuple runtime
described below; historical host fixtures exercise `list_task_lists` only. The maintained resource-only `workspace_app.py` now constructs the
actual strict app; Go Lifecycle optionally owns its private runtime/catalog.
There is no production approval default, ordinary full-server startup,
or supported broader tool inventory. Other tools and normal HTTP startup fail
closed. This is not release or live-Google acceptance.

From repository root, using the existing isolated runtime:

```sh
scratch/google-upstream-runtime/venv/bin/python -I -B source/server/integrations/google_workspace/upstream_prepare.py
sh source/server/integrations/google_workspace/upstream_run_offline.sh
```

**Run preparation and all tests using that scratch runtime sequentially.**
Preparation replaces the shared derived source tree; never run it while a child
or test is importing or executing that tree. The pytest scratch directory is
also shared. Concurrent preparation/test operation is unsupported.

The maintained suite covers source-provenance rejection (also under `python -O`),
actual upstream decorator/service execution against fake HTTP, exact destination
restrictions, redirect rejection, missing admission/grants/approval, no refresh
or auth fallback, and fixed single-attempt 401/403 error handling. The opt-in Go
`TestPrivateUpstreamIntegration` additionally composes real Manager admission,
production owned transport, Python gate, and that actual upstream tool. Set
`CERCANO_PRIVATE_UPSTREAM_PYTHON` to the absolute isolated Python path when running
it from `source/server`; it requires prior preparation and does not install anything.
The composed fixture's audit guard begins after imports; neither it nor the
separate guarded suite is a native sandbox or whole-upstream no-write proof.
No live accounts, native keychain acceptance, or unapproved tool scopes are implied.

`private_launcher.run_private(trusted_app_factory,
required_scopes=frozenset({...}))` is the production library bootstrap API.
Required scopes must be supplied explicitly by reviewed static bootstrap code
(the Go owner's trusted static arguments may select that code). There is no
CLI, dynamic app-module configuration, environment-derived authority, or
secret/metadata bootstrap in argv, environment or files. The parent supplies a
clean environment and fd3 AF_UNIX stream listener, fd4 readiness write pipe,
fd5 owner read pipe. The launcher validates descriptor kinds/directions, marks
them noninheritable, wraps the factory's app before lifespan startup, uses only
uvicorn's explicit socket path, and publishes fixed `READY\n` after startup.
Owner EOF (or unexpected control data) terminally closes admission before
closing acceptors and cooperative lifespan shutdown. A synchronous EOF poll
before READY fences already-observable EOF; EOF arriving after that poll is
asynchronous, so the Go owner's terminal cancellation/readiness fence remains
mandatory. Parent must bound startup/shutdown, kill/reap on timeout, and own
namespace cleanup. Already-admitted external effects cannot be undone.

The factory is trusted code, not sandboxed: it must not start OAuth/provider
flows, independent listeners, subprocesses or persistent credential clients.
The launcher disables dependency logging, proxy forwarding, websocket support
and HTTP server/date headers. Admission failures remain generic. The separate
verification fixture supplies actual pinned FastMCP HTTP evidence; it is
explicitly synthetic. The separate upstream host fixture now invokes the actual
resource-only factory, not ordinary upstream Workspace startup.

## Historical one-tool factory and application evidence

`workspace_app.create_private_workspace_app(policy)` validates an explicit strict
`ApprovedToolPolicy` before dependency imports, constructs a fresh `auth=None` app
with only real patched `list_task_lists` (Tasks v1, exactly `tasks.readonly`), and
restores task-local policy after lifespan. Recursive route inventory is only
`/mcp` POST/DELETE, no mounts or login/token/callback/discovery routes; inventory
alone is not admission approval. Policy possession is trusted-library authority,
not human production approval or a malicious-Python sandbox. No default runtime
or approved policy is shipped.

Recorded, not rerun here: final resource re-review reports **48 strict tests historically** (later one-tool closure: 53;
current five-tuple maintained suite: 219) and
cold factory/lifespan success. The maintained cold probe installs guards before
imports without MIME preinitialization or IPv6 substitution. Exactly one allowed
urllib3 AF_INET6 bind to `::1:0` is a local ephemeral capability check, **not
outbound traffic or a serving listener**; no forbidden events. Literal zero-bind
claims are withdrawn. Run the maintained probe sequentially with the prepared venv:

```sh
scratch/google-upstream-runtime/venv/bin/python -B verification/google-workspace-private/cold_bootstrap_probe.py
scratch/google-upstream-runtime/venv/bin/python -B verification/google-workspace-private/cold_bootstrap_probe.py --tests
```

Actual `TestPrivateUpstreamIntegration` now uses this unchanged factory app through
the production inherited-listener launcher; normal/race passes cover discovery,
fake Google success/401/no replay, missing scope, disconnect and cleanup. Actual
`TestPrivateApplicationIntegration` also passes normally/under race with
`CERCANO_PRIVATE_UPSTREAM_PYTHON` explicitly set, including independent final race
re-review after the Go cancellation fix. It uses real Lifecycle, seeded coordinated
credentials, exact catalog and ordinary Registry Execute, not a hand-built client.
Absent-runtime, catalog-rejected, disconnect, fence, revision and close pass.
Without opt-in these tests may SKIP. Host fixtures precondition MIME/IPv6 and
therefore are not the cold-import evidence; the separate probe supplies that.

The earlier absence of an integrated client flow is superseded by
`scratch/google-client-acceptance-rereview.md`: bounded one-tool client Connect,
synthetic OAuth callback/exchange, explicit startup, permission loop, revision
rotation/restart/reconnect/disconnect pass with caveats. Restart is in-process
reconstruction over retained memory, not durable/native process restart; this
does not establish production composition of the full five-tool selection.
No live Google, broad inventory or packaged release startup is accepted. Current
UID/root remains trusted; known Python-path guards are not an OS/native sandbox.
Home ACL rejection is not relaxed by temp-root tests; platform/native-keychain,
packaging, genuine metadata, scope approval and live/release gates remain.
Transient catalog publication during cancellation is possible before drain;
the epoch/pre-install argument is inspected, not a forced scheduling regression.
See `scratch/google-resource-server-rereview.md`,
`scratch/google-private-application-rereview.md` and the
[limitations ledger](../../../../docs/google-workspace-integration-limitations.md).
Earlier 30-case/preparation and fresh-test-app reports remain historical, not
current factory absence or broad readiness. No tests were rerun for this update.

## Python interface

* `PrivateAdmissionMiddleware(app, *, _owner)` implements ASGI HTTP request admission; lifespan passes through, websockets close with code 1008. `_owner` must be an internal `_Owner`, never supplied by requests. Middleware instances share one owner per child/event loop.
* Internal `_Owner(required_scopes: frozenset[str], *, wall=time.time, mono=time.monotonic, replay_capacity=4096)` has no scope defaults; empty or malformed bootstrap is rejected. Clock injection and capacity override serve deterministic tests. `close()` is terminal, fences new admission and credential use, and clears replay state. The owner-EOF launcher calls it before shutdown.
* `current_admission() -> Admission` exposes a frozen, slotted value with generation, credential revision, connection, client ID, subject, email, frozenset grants and original timestamps. No token, metadata JSON or mutable mapping is exposed.
* Internal `_credential_token() -> str` is the only credential-access seam. It rechecks active request, live owner, conservative clock and original token expiry minus 30 seconds on **each use**. Do not cache the result, construct persistent token-bearing services, or refresh/retry credentials. This is not a general token resolver.
* `AdmissionDenied` always has the same generic message. Invalid HTTP admission returns only `403`, `text/plain`, `private request rejected`; no diagnostic metadata or logging. Downstream application exceptions are not translated or logged by this layer.

The ContextVar is reset on every exit. A shared private request lifetime guard also invalidates contexts inherited by spawned tasks when the request returns. Already admitted operations may continue past `accept_until`, but token use still checks expiry and ownership. Channel closure does not undo external effects or revoke the Google token.

## Exact wire schema

One `X-Cercano-Private-Metadata` header, containing **canonical padded standard base64** of UTF-8 JSON (not base64url). Base64 bytes must round-trip exactly; JSON whitespace/key ordering are unconstrained. JSON must be one object with exactly the following fields. Duplicate JSON keys at every nesting depth, extra/missing fields, NaN/Infinity, incorrect types and booleans masquerading as integers are rejected.

| Field | Exact type and interpretation |
|---|---|
| `version` | integer `1` |
| `bearer_sha256` | 64 lowercase hex characters; SHA-256 of exact ASCII token bytes after `Bearer ` |
| `body_sha256` | 64 lowercase hex characters; SHA-256 of complete exact HTTP body (including empty) |
| `endpoint` | string exactly `http://private.invalid/mcp` |
| `method` | string exactly matching ASGI method; only `GET`, `POST`, `DELETE` |
| `target` | ASCII escaped target, exactly `raw_path` plus `?` and nonempty raw query when present; maximum 4096 characters; raw path must be `/mcp` |
| `session` | string (1–256 printable ASCII characters), exactly `Mcp-Session-Id`, or JSON `null` as explicit no-session/initialization marker when header absent |
| `protocol_headers` | exact object with `mcp-protocol-version`, `content-type`, `accept`; each value is null for absent header or exact printable ASCII header value, 1–1024 characters |
| `nonce` | fresh unpredictable attempt identifier; 22–128 characters from `[A-Za-z0-9_-]` |
| `generation` | unpredictable child generation; same identifier grammar |
| `credential_revision` | opaque credential revision; same identifier grammar; new revision requires a fresh child |
| `connection` | opaque connection identifier; same identifier grammar |
| `client_id` | host-derived OAuth client provenance, 1–512 printable ASCII characters |
| `subject` | host-validated Google subject, 1–512 printable ASCII characters |
| `email` | host-validated verified email, 1–512 printable ASCII characters, exactly one `@` with nonempty sides; receiver does not independently verify identity |
| `granted_scopes` | array of 1–128 distinct nonempty printable ASCII strings, at most 2048 characters each, no spaces; must include every scope from trusted bootstrap |
| `issued_at` | integer Unix seconds, positive and at most 253402300799 |
| `accept_until` | same timestamp type; exclusive admission deadline |
| `token_expires_at` | same timestamp type; original host-derived absolute token expiry |

Authorization is exactly one `Authorization: Bearer <token>` with RFC6750-style ASCII token alphabet `[A-Za-z0-9._~+/-]+` followed by optional `=` padding, at most 8192 characters including prefix. Exactly one `Host: private.invalid` and ASGI scheme `http` are required. Every header name is cardinality-one, including unknown names (case-insensitive); optional headers use explicit null rather than empty strings. Header count ≤64, total header name/value bytes ≤32768, encoded metadata ≤16384 bytes. Body ≤1048576 bytes and total receive wait ≤5 seconds. These are application-layer limits, not substitutes for future HTTP parser/concurrency limits.

Each successful first request binds `(generation, credential_revision, connection, client_id, subject, email)` once. Every subsequent request must equal that tuple. Grants can vary only if required bootstrap scopes remain present; configured scopes are never substituted as grants. The receiver cannot detect a dishonest trusted host or assess nonce entropy; issuance must derive all identity, grant and expiry claims from one admitted credential snapshot.

Time check: `issued_at <= now < accept_until <= issued_at + 30`, and `accept_until <= token_expires_at - 30`. No future-issue tolerance. Effective time is the maximum of wall clock and startup wall time plus monotonic elapsed time. Any observed wall or monotonic rollback permanently closes the owner. Forward jumps fail conservatively. Deadlines never slide on cache/request reuse.

Nonce consumption occurs synchronously before downstream dispatch, even if downstream fails or is cancelled. Replay entries remain through their exclusive admission deadline. Expired entries alone are removed; capacity exhaustion rejects without evicting unexpired entries. One event loop per owner is required; cross-thread sharing is unsupported. Metadata and Authorization headers are stripped from the downstream ASGI scope. Body is replayed unchanged once; subsequent receive calls delegate for disconnect/stream semantics.

## Offline verification

From repository root:

```sh
scratch/google-upstream-runtime/venv/bin/python -I -B source/server/integrations/google_workspace/test_private_admission.py -v
```

Tests use stdlib unittest and actual ASGI scope/receive/send calls, not FastMCP or Workspace imports. An audit hook installed before imports denies network connect/bind/DNS, non-Unix sockets, process launch and audited file writes; asyncio's local self-pipe remains allowed. This is an offline Python audit guard, not an OS/native-code sandbox. No inherited descriptor or actual EOF integration is claimed: owner-close tests invoke the terminal owner transition directly. See `scratch/google-private-admission-python.md` for executed results and remaining boundaries.

## Actual HTTP acceptance (opt-in)

See `verification/google-workspace-private/README.md` for the separate Go
exact-descriptor-helper runner and synthetic FastMCP fixture. No global Go test
requires Python. See `scratch/google-private-launcher.md` for executed evidence.
