# Google Workspace Phase 1 — source audit

Historical source audit plus superseding bounded runtime evidence. The unchanged
upstream strict contract remains blocked; the maintained one-tool resource-only
adaptation and Lifecycle composition now have separate offline acceptance.

## Current bounded resource/application checkpoint (2026-11-28)

The strict policy-bound `workspace_app.py` factory serves only the real patched
Tasks v1 `list_task_lists`, exactly `tasks.readonly`. Actual opted-in owned-host
and Lifecycle/catalog integration passed normally and under race with fake Google;
final independent Go re-review passed after the cancellation fix. Lifecycle owns
runtime/catalog cleanup and fresh revision-bound admission. No default runtime or
policy approval exists; the complete feature/scope inventory remains unapproved.

Final resource re-review records **48 strict tests** and an unsuppressed cold probe:
exactly one permitted urllib3 IPv6 `::1:0` local capability bind, **not outbound
traffic or a serving listener**, no forbidden events. This replaces literal
zero-bind wording. Current UID/root trust and Python instrumentation are not an
OS/native sandbox; home ancestor ACL rejection is preserved. Native keychain,
platform runtime, packaging, genuine registration, scope approval and separately
authorized live/release acceptance remain gates.

The modal whitelists upstream `ready`, `setup-required`, `unavailable` and legacy
`disabled`; unknown states fall to UNAVAILABLE. Settings directs users to the
account modal, not an always-disabled claim. Credentials do not imply readiness.

The actual Lifecycle test seeds synthetic credentials; account RPC/UI and OAuth
callback/persistence/refresh tests are separate slices. No single actual client
Connect -> browser/fake issuer OAuth callback -> persisted grant -> tool discovery/
call -> refresh/restart/reconnect/disconnect path has exercised all boundaries
together. Full upstream startup, broad tool inventory and live product readiness
are not established. Earlier fresh-test-app-only and absent-composition claims
are historical, superseded only for this bounded resource/application slice.

See [current evidence and residual limits](google-workspace-integration-limitations.md#current-bounded-resourceapplication-checkpoint-2026-11-28)
and [recorded verification](google-workspace-offline-verification.md#current-bounded-resourceapplication-checkpoint-2026-11-28),
including `scratch/google-resource-server-rereview.md`,
`scratch/google-private-application-rereview.md` and
`scratch/google-private-ui-state.md`. No tests were rerun for this docs-only update.

## Earlier slice records — historical, superseded where noted

The records below retain their original evidence boundaries. Any statement that
application/factory wiring is absent, tools are always disabled, or only a fresh
test app was composed describes that earlier checkpoint, not current source.
The current checkpoint above takes precedence; it does not grant live approval.

Date: 2026-11-28. Source audit with subsequent pinned-source runtime probes; strict upstream acceptance remains **blocked**. The earlier source-only/runtime-unavailable observation is superseded by the evidence below.
Evidence: completed audit task `task_2ab34edab628ddfb26330e65d24e2dc7`, retrieved by the parent conversation. A documentation worker could not access that conversation-scoped result; this record supersedes its missing-evidence placeholder.

## Pin and prerequisites

Repository: https://github.com/taylorwilsdon/google_workspace_mcp
Pinned revision: `6df4ad5a9fd1209f1e946c12cdffa64226b5f694` (audit's public read-only `git ls-remote HEAD` result).
Upstream declares version 2.7.1, MIT licensing, Python >=3.11, FastMCP >=4.1.2 and Google API/auth dependencies (`pyproject.toml:12–32`). Preserve upstream license/notices when distributing a patch. Dependency resolution is now frozen to the upstream `uv.lock` (blob `0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5`), not merely the source revision.

The audit's initial Python 3.14.6/no-`uv` observation is historical and superseded. With user-authorized project-local provisioning, CPython 3.13.9 and uv 0.9.13 now run the unchanged pin with frozen test dependencies. Seven imports and 27 upstream provider baseline tests pass. This is source-only readiness (`--no-install-project`), not installed-wheel acceptance: the offline project-install attempt failed resolving uncached `setuptools>=61.0`/`wheel` build requirements. No Google account/API access occurred. See the [durable harness and provisioning pins](../verification/google-workspace-upstream/README.md).

External mode uses `MCP_ENABLE_OAUTH21=true` and `EXTERNAL_OAUTH21_PROVIDER=true` (`auth/oauth_config.py:95–113`). HTTP setup still requires configured Google client ID, while external mode avoids the ordinary client-secret requirement (`core/server.py:674–693`). Do not fabricate registration metadata.

All upstream paths/lines below refer to [the pin](https://github.com/taylorwilsdon/google_workspace_mcp/tree/6df4ad5a9fd1209f1e946c12cdffa64226b5f694), not moving main.

## Findings: unmodified integration is blocked

| Boundary | Source-reviewed evidence | Required disposition |
|---|---|---|
| Actual grants | `auth/external_oauth_provider.py:204–216` assigns server required scopes; `:227–247,275–314` uses userinfo for identity. `auth/service_decorator.py:454–463` then checks those scopes. | Validate actual grants, not requested/configured scopes. |
| Actual expiry | Provider `:211` assigns now plus session duration; cached identity can produce another synthesized expiry (`:178–202,244–247`). `auth/oauth21_session_store.py:1239–1253` assumes one-hour fallback expiry. | Enforce authoritative absolute expiry; never extend lifetime locally. |
| Account/session binding | Provider `:204–216,303–314` supplies email/sub; decorator `:426–448` rejects email mismatches; session store `:767–823` checks verified email/session mapping. | Useful partial checks, not proof of Cercano account/subject/revision binding throughout reconnect/disconnect. |
| Refresh | Session store `:1163–1182` creates raw-token credentials with refresh_token=None, but `:1160` first attempts provider recovery and proxy path `:1134–1142` carries refresh credentials. | Strict mode must exclude alternate recovery and refresh paths. Raw external tokens themselves are not shown to refresh. |
| Persistence | External mode skips store_session (`:1187–1207`), but general session state includes OAuth state (`:236–245,262–290`). `auth/credential_store.py:219–243` serializes access/refresh credentials; `:88–112` selects credential directory. | Enforce no credential/OAuth-state persistence across all reachable strict-mode paths. |
| Login/fallback | Decorator `:381–404` separates OAuth21 and legacy paths; `auth/google_auth.py:1470–1511` can start login, `:1229–1269` refreshes/persists. | Presence does not prove external-mode reachability; explicitly exclude and test those paths. |
| Tool scopes | `core/tool_registry.py:195–245` hides login and filters tools by metadata. Decorator `:486–493` treats missing scopes as requested scopes in fallback. | Filtering is not actual-grant validation. Reject missing metadata and scope-success fallback. |
| Lifecycle | `core/server.py:848–875` selects external provider/clears OAuth client storage; provider `:218–225` clears cache/workers on close; `:323–324` delegates non-ya29 tokens to inherited JWT verification. | Prove strict-mode behavior, including inherited verification, caches and shutdown, with executable tests. |

## Required patch and maintenance ownership

Cercano integration maintainers own a narrowly isolated pinned upstream patch or upstream contribution and regression suite. No patch is implemented by this audit. Required behavior:

1. Authoritatively validate actual grants, absolute expiry, Google subject and appropriate client/audience binding; reject missing/malformed/expired/mismatched metadata.
2. Require validated short-lived bearer credentials per request; exclude proxy recovery, legacy credentials, service accounts/gateway alternatives and session-only fallbacks.
3. Prohibit independent login, refresh, credential persistence and OAuth-state writes; use non-refreshable request-scoped credentials.
4. Bound cache lifetime by real expiry and invalidate stale connections/sessions on replacement or disconnect.
5. Publish only reviewed individual tools with required-scope metadata. Keep Cercano tool confirmations separate from consent.

Costs: maintained patch/rebases, security review on upgrades, dispatch/cache/fallback tests, and actionable authentication failures. Sending refresh tokens or accepting plaintext storage is not a workaround. If validation requires a new trusted host-attestation protocol or deployment topology, escalate that new architecture rather than silently choosing it.

Cercano must independently provide endpoint-bound runtime bearer delivery, revision-aware credential admission, identity binding, cancellation/invalidation and no automatic mutation replay. No tokens in ordinary environment values, arguments, MCP config, logs or status.

## Executable probes — strict acceptance BLOCKED

The actual pinned upstream code has executed with mocked Google identity, service and storage boundaries, not integrated HTTP or live Google. The [durable harness](../verification/google-workspace-upstream/README.md) records reproducible provisioning, command modes and limits. From the repository root:

```sh
bash verification/google-workspace-upstream/run-offline.sh guard-check # exit 97; expected one import-time DNS denial
bash verification/google-workspace-upstream/run-offline.sh imports     # exit 0; seven imports
bash verification/google-workspace-upstream/run-offline.sh tests       # exit 0; 27 passed
bash verification/google-workspace-upstream/run-offline.sh contracts   # exit 1; 11 failed, 3 passed
```

The 14 desired-safe contract probes have no setup errors and zero blocked events (as do imports/baseline). Failures demonstrate configured rather than actual grants, synthesized/sliding expiry, inherited JWT delegation, mocked proxy refresh-credential recovery, unvalidated raw fallback and missing-scope service fallback. Passing controls reject invalid identity and closed providers, and show non-refreshable/no-store raw conversion when proxy mappings are absent. JWT delegation is not proof of JWT acceptance; raw/session helper calls and populated-store mocks do not establish full HTTP route reachability. These results are not general no-persistence or lifecycle acceptance. The guard is a bounded Python audit hook, not an OS/native sandbox.

The results in this section are historical unchanged-source evidence, not results
for the later experimental patch. Production binding remains absent. Reviewed
private transport (`859123214639`) and metadata/launcher (`bf28e21fd12c`)
foundations now pass synthetic production-host MCP integration; the unactivated
real Tasks sample adaptation passes bounded direct-tool tests. See the current
foundation record below. Bounded independent review completed: sequential reruns reproduced 27 passed baseline tests, 11 failed / 3 passed contracts, guard exit 97 and seven passing imports, with no blocking harness defect for sequential use. The failures are overlapping probes, not 11 independent vulnerabilities. Absent authoritative grant/expiry attestation is not proof of acceptance of live expired Google tokens. Installed dependency files/hashes were not independently revalidated; shared pytest basetemp requires sequential-only runs. See `scratch/google-upstream-review.md` for the review and limitations. The earlier unresolved-channel conclusion is superseded by the selected private
local host issuance metadata mechanism and reviewed foundations below. It is not
an auth broker, diagnostic tokeninfo authority or new signing service. Fail closed
until full upstream acceptance; the selected design does not enable tools.

Still required: revoked tokens; complete account/subject/session/revision binding; reconnect/disconnect races; login/refresh/persistence exclusion over reachable routes; token leakage, shutdown and unsafe replay contracts; integrated Cercano-to-upstream HTTP acceptance and packaged-install readiness. Genuine application metadata and separate authorization remain live-test gates. Exact historical run evidence is in ignored `scratch/google-upstream-runtime.md` and `scratch/google-upstream-contract.md`; the durable harness is the reproducible record.

## Historical checkpoint — reviewed foundations, not upstream acceptance

Private transport `859123214639` and metadata/launcher `bf28e21fd12c` are reviewed
foundations. Actual production-host synthetic MCP integration passed normally and
under `-race` using the canonical per-user temporary root accepted by unchanged
production authority. The original home ancestor ACL still rejects; this is not
native-keychain acceptance or permission relaxation. Parent fresh race suites for
Google Workspace, credentials, MCP host and filelock passed with **both host and
metadata Python opt-in environment variables** set.

Installed MCP 2.3.0 per-message context propagation resolves the earlier ordinary
stateful request-response ContextVar limitation. Durable three-request proof
checks distinct current admissions and revoked/token-cleared prior objects;
background/detached/SSE/reconnect modes remain unaccepted. Lifetime/numeric-format,
root/socket continuity, casefold headers and raw bootstrap traceback findings are
corrected. Namespace validation is not atomic with connect/unlink and is not an
absolute same-UID sandbox.

The selected private local metadata design has no auth broker/tokeninfo authority.
The experimental real Tasks sample patch corrects source provenance/preparation,
destination policy and 401/403 login advice. Recorded bounded validation is 30
cases plus 4 preparation tests, with normal/`-O` passes: the fixes report records
30 guarded cases normally and 4 preparation tests in each interpreter mode;
the optimized 30-case integration pass is parent-reported. **Bounded single Tasks
sample MCP composition PASS: normal and race**, independently reviewed in
`scratch/google-final-composition-review.md`. This is not full upstream
resource-server startup, production application composition, an approved
product/tools inventory or release readiness. Keep tools disabled. See the
[current evidence and exclusions](google-workspace-integration-limitations.md#selected-implementation-record-and-new-bounded-evidence-2026-11-28)
and [verification record](google-workspace-offline-verification.md#superseding-reviewed-foundation-evidence-2026-11-28).
The unchanged-source findings above remain historical evidence, not experimental
patch results. No tests were rerun for this docs-only reconciliation.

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

## Candidate feature/tool/scope inventory — UNAPPROVED

This is a deliberately read-only candidate from the audit, **not a reduction of the agreed product scope, final support commitment, or authorization to configure scopes/sign in**. The complete supported read/write feature set still requires review. Scope suffixes use `https://www.googleapis.com/auth/`.

| Candidate feature | Exact tools at pin | Candidate scopes | Source |
|---|---|---|---|
| Mail search/read | search_gmail_messages, get_gmail_message_content, get_gmail_thread_content, list_gmail_labels | gmail.readonly | gmail/gmail_tools.py:1747,1849,3859,4132 |
| Calendar read | list_calendars, get_events | calendar.readonly | gcalendar/calendar_tools.py:61,127 |
| Drive search/read | search_drive_files, get_drive_file_content, list_drive_items | drive.readonly | gdrive/drive_tools.py:172,459,845 |
| Docs read/export | get_doc_content, get_doc_as_markdown | documents.readonly plus drive.readonly | gdocs/docs_tools.py:256–266,2824–2834 |
| Sheets read | get_spreadsheet_info, read_sheet_values | spreadsheets.readonly | gsheets/sheets_tools.py:154,240 |
| Slides read | get_presentation | presentations.readonly | gslides/slides_tools.py:90–91 |

Upstream identity scopes include openid, userinfo.email and userinfo.profile (`auth/scopes.py:16–18`); the minimal identity union remains unapproved. Treat Gmail/Drive read access as restricted-scope review candidates and Calendar/Docs/Sheets/Slides reads as sensitive-scope review candidates, pending confirmation against current Google classifications and actual data flows. Read-only does not remove privacy or verification obligations.

Writes, sends, deletes, sharing, Chat, Forms, Contacts, Tasks, Apps Script and unlisted tools are not covered by this candidate, not permanently excluded from the product. Administrator privileges, impersonation and domain-wide delegation remain outside approved scope. Do not enable upstream defaults or silently request broad permissions. Genuine registration, consent/test-user setup, Google verification/security assessment where applicable, and separately authorized live tests remain release gates.
