# Google Workspace feature/tool/scope inventory — UNAPPROVED

Review draft, updated 2026-11-29. **Product direction confirmed: broad end-user READ AND WRITE across Gmail, Calendar, Drive, Docs, Sheets, Tasks and the wider suite. No exact OAuth scope/permission approval, enablement, sign-in authorization, or support commitment.** The earlier read-only selection is superseded as a product boundary. Section 3 retains that historical initial read sample; section 9 adds an initial representative read/write annex including Slides, not an exhaustive catalog or final scope union.

## 1. Status and authority

- The confirmed read/write product direction is not approval of any exact tool/action selection or OAuth scope set. Historical read-only exclusions below do not limit that direction; all unsampled services and actions still require audit.

- **Historical inventory sample: `list_task_lists` only**, an unactivated experimental Tasks-list sample. For the later committed 16-tuple source-runtime engineering ceiling and explicit dispositions of all 118 IDs, see [Google Workspace strict support](google-workspace-strict-support.md); this historical inventory does not establish current executable support. The linked ceiling also records independently reviewed bounded offline seven-app host evidence at `d19011d92c40`, for the previous 15 only. The sixteenth Docs tuple has separate [source-runtime and host/oracle evidence](google-workspace-offline-verification.md#docs-host-and-oracle-checkpoints); a separate [reviewed installed16 fixture](../verification/google-workspace-package/private-host-acceptance.md#installed16-reviewed-offline-fixture) covers shell discovery and direct synthetic dispatch. Neither replaces the `original5` default or establishes live or release acceptance. Historical sample evidence includes the actual policy-bound resource-only factory and Go Lifecycle-owned runtime/catalog, with opted-in normal/race offline integration and independent cancellation re-review. That historical sample ceiling was Tasks v1, exactly `tasks.readonly`; final cold review records 48 strict tests and one allowed local IPv6 capability bind (not outbound). Those are historical results, not tests rerun for this inventory. `list_tasks` (listing individual tasks) is **not** that sample.
- All other tool IDs below are **potential future candidates: not supported, strict-adapted, or integration-audited by this inventory**. Inspecting decorator metadata is not behavioral/security acceptance. Even the sample is not production support or full application/startup acceptance.
- No default private runtime or approved policy is supplied; keep unapproved tools disabled. No config, credentials, source, tests, specs or plans are changed by this document. Existing audit explicitly requires this state; no new runtime/configuration validation is claimed.
- Select and review features first. Only after explicit approval of that selection, request its exact scope union **upfront at connection/consent**, including separately selected identity scopes. Do not request this entire candidate union now, add scopes silently on tool invocation, or inherit upstream defaults. An empty/unselected feature set authorizes **no default scopes**, including identity scopes.
- Admission must use actual grants and reviewed individual-tool metadata, not requested scopes, broad service enablement, or an assumed scope hierarchy. Missing metadata must fail closed in a future supported implementation. OAuth consent is separate from tool confirmation.

Evidence: [current checkpoint](google-workspace-integration-limitations.md#current-bounded-resourceapplication-checkpoint-2026-11-28), `scratch/google-resource-server-rereview.md`, `scratch/google-private-application-rereview.md`, and the [phase-1 audit](google-workspace-phase1-audit.md). Earlier `scratch/google-final-composition-review.md:11–19,43–47` is historical fresh-test-app evidence, superseded only for the bounded actual factory/Lifecycle composition. The Tasks candidates here extend the older audit's candidate table, which omitted Tasks; they do not change its approval state.

## 2. Static source boundary and interpretation

Upstream repository: <https://github.com/taylorwilsdon/google_workspace_mcp>, recorded pin **`6df4ad5a9fd1209f1e946c12cdffa64226b5f694`**. Local evidence is `scratch/google-upstream-runtime/provenance.txt:3–5` and the source under `scratch/google-upstream-runtime/upstream/`. This run read source text only: no upstream import, execution, installation, account access or token endpoint call. Recorded pin provenance was read, not independently re-hashed here.

In source citations below, paths are relative to that upstream checkout; the same paths can be opened at the [pinned tree](https://github.com/taylorwilsdon/google_workspace_mcp/tree/6df4ad5a9fd1209f1e946c12cdffa64226b5f694). IDs are literal decorated function names. Required groups are the literal `scopes` argument to `require_google_service` or each entry of `require_multiple_services`, **not** broad service families in `TOOL_SCOPES_MAP`.

Resolution evidence: `auth/service_decorator.py:624–689` defines `SCOPE_GROUPS` and `_resolve_scopes`; `:930` attaches `_required_google_scopes`; `:937–1100` implements multi-service metadata. Literal OAuth strings are in `auth/scopes.py:16–68`.

### Exact group → actual Google OAuth scope dictionary

Every table entry in section 3 resolves through this dictionary; multi-group entries require the **union**, not alternatives.

| Literal required group | Scope constant | Actual OAuth scope | Primary-doc classification established in this review |
|---|---|---|---|
| `tasks_read` | `TASKS_READONLY_SCOPE` | `https://www.googleapis.com/auth/tasks.readonly` | **Unknown/unverified**: [G1] establishes meaning, not sensitivity tier |
| `calendar_read` | `CALENDAR_READONLY_SCOPE` | `https://www.googleapis.com/auth/calendar.readonly` | **Unknown/unverified**: [G2] establishes meaning, not sensitivity tier |
| `drive_read` | `DRIVE_READONLY_SCOPE` | `https://www.googleapis.com/auth/drive.readonly` | **Restricted**, explicitly [G3] |
| `docs_read` | `DOCS_READONLY_SCOPE` | `https://www.googleapis.com/auth/documents.readonly` | **Sensitive**, explicitly [G4] |
| `sheets_read` | `SHEETS_READONLY_SCOPE` | `https://www.googleapis.com/auth/spreadsheets.readonly` | **Sensitive**, explicitly [G5] |
| `gmail_read` | `GMAIL_READONLY_SCOPE` | `https://www.googleapis.com/auth/gmail.readonly` | **Restricted**, explicitly [G6] |

Unknown does **not** mean non-sensitive or exempt. The earlier audit's Calendar sensitivity suggestion is not promoted to verified fact: the targeted Calendar page does not label tiers. No further broad research was performed to resolve Calendar/Tasks classification.

## 3. Historical initial read sample: exact tool IDs → literal required scope groups

Status **S** = implemented/tested experimental strict sample, still disabled/unapproved. **F** = future-only candidate, unsupported and not strict-integration-audited. Scope URLs for each literal group are given verbatim in section 2.

| App / candidate user-visible feature | Exact tool ID | Literal required group(s) | Status | Static decorator/function evidence |
|---|---|---|---|---|
| Tasks: list task-list containers | `list_task_lists` | `tasks_read` | S | `gtasks/tasks_tools.py:96–98` |
| Tasks: inspect one task-list container | `get_task_list` | `tasks_read` | F | `gtasks/tasks_tools.py:152–154` |
| Tasks: list individual tasks | `list_tasks` | `tasks_read` | F | `gtasks/tasks_tools.py:354–356` |
| Tasks: read one task | `get_task` | `tasks_read` | F | `gtasks/tasks_tools.py:594–596` |
| Calendar: list calendars | `list_calendars` | `calendar_read` | F | `gcalendar/calendar_tools.py:61–62` |
| Calendar: read events | `get_events` | `calendar_read` | F | `gcalendar/calendar_tools.py:127–128` |
| Drive: find files | `search_drive_files` | `drive_read` | F | `gdrive/drive_tools.py:172–173` |
| Drive: retrieve file content | `get_drive_file_content` | `drive_read` | F | `gdrive/drive_tools.py:459–460` |
| Drive: list items | `list_drive_items` | `drive_read` | F | `gdrive/drive_tools.py:845–846` |
| Docs: read document/file content | `get_doc_content` | `drive_read` **and** `docs_read` | F | `gdocs/docs_tools.py:256–266` |
| Docs: read/export as Markdown | `get_doc_as_markdown` | `drive_read` **and** `docs_read` | F | `gdocs/docs_tools.py:2824–2834` |
| Sheets: inspect spreadsheet | `get_spreadsheet_info` | `sheets_read` | F | `gsheets/sheets_tools.py:154–155` |
| Sheets: read cell values | `read_sheet_values` | `sheets_read` | F | `gsheets/sheets_tools.py:240–241` |
| Gmail: search messages | `search_gmail_messages` | `gmail_read` | F | `gmail/gmail_tools.py:1747–1748` |
| Gmail: read message content | `get_gmail_message_content` | `gmail_read` | F | `gmail/gmail_tools.py:1849–1850` |
| Gmail: read thread content | `get_gmail_thread_content` | `gmail_read` | F | `gmail/gmail_tools.py:3859–3861` |
| Gmail: list labels | `list_gmail_labels` | `gmail_read` | F | `gmail/gmail_tools.py:4132–4133` |

### Historical read-sample scope unions and breadth to review

The following selections and exclusions describe the earlier sample only, not the confirmed read/write product direction.

- **Tasks:** `https://www.googleapis.com/auth/tasks.readonly`. Google describes this as “View your tasks” [G1]; it is broader than just listing task-list containers. Existing strict sample destination enforcement is GET Tasks-list only; the same grant does not authorize exposing other endpoints/tools in the host policy.
- **Calendar:** `https://www.googleapis.com/auth/calendar.readonly`. Google describes access to see/download any accessible calendar [G2], not just a selected calendar or free/busy. Narrower event/calendar-list scopes exist, but substituting them requires a separate metadata/behavior review; this draft records the pin faithfully.
- **Drive:** `https://www.googleapis.com/auth/drive.readonly`. View/download **all** user-accessible Drive files [G3], not only app-selected files. Read-only is broad data access and restricted.
- **Docs:** `https://www.googleapis.com/auth/documents.readonly` **plus** `https://www.googleapis.com/auth/drive.readonly`. The multi-service decorators explicitly require both. This feature therefore carries restricted Drive scope even though the Docs-only scope is sensitive. `get_doc_content` describes support for Drive files such as `.docx`; `get_doc_as_markdown` has `include_comments=True` by default (`gdocs/docs_tools.py:2824–2846`). Those data paths/options require future review, not silent coverage by a “Docs read” label.
- **Sheets:** `https://www.googleapis.com/auth/spreadsheets.readonly` for the two selected tools only. The broad upstream read-only **service** map also adds `drive.readonly`; those selected per-tool decorators do **not**. Do not inherit it. Google states scopes apply to the spreadsheet file, not one tab [G5]. Spreadsheet discovery by Drive is not selected here.
- **Gmail:** `https://www.googleapis.com/auth/gmail.readonly`. Google describes viewing messages and settings [G6]; selecting only label listing would still request the pin's broad read grant unless separately redesigned. Sending, drafting, label mutation and settings changes are not selected.

If only these historical read-sample tools were eventually selected unchanged, the hypothetical API union is exactly the six distinct OAuth URLs in section 2. This is a review calculation, **not** a configured/requested scope set; identity is separate below. Selecting only the strict sample would use only `tasks.readonly` at the API layer.

## 4. Explicit identity selection, never implicit defaults

| Identity purpose | Explicit scope spelling | Upstream evidence / review disposition |
|---|---|---|
| OIDC subject/identity | `openid` | `OPENID_SCOPE`, `auth/scopes.py:18`; explicitly selected only if identity flow approved |
| Email claim/account identification | `email` (Google OIDC spelling); upstream constant is `https://www.googleapis.com/auth/userinfo.email` | `auth/scopes.py:16`; [G7] documents `openid email`, and email/email_verified claims. Document and validate the spelling/normalization used by a future integration; do not blindly add both spellings or rely on string equality across aliases |
| Profile/name/photo | `profile`; upstream constant `https://www.googleapis.com/auth/userinfo.profile` | `auth/scopes.py:17`; **not selected** by this candidate; no established need |

Upstream `BASE_SCOPES` includes email, profile and openid; `PROTOCOL_AUTH_SCOPES` includes userinfo.email and openid (`auth/scopes.py:145–148`). These are upstream behavior, **not Cercano defaults or approval**. [G7] establishes identity semantics, not a sensitivity-tier table; identity sensitivity classification is **unverified in this bounded review**. Email permission does not grant mailbox access. Identity does not authorize impersonation or domain-wide access.

## 5. Superseded read-only exclusions and remaining service audit

The prior draft excluded create/update/delete/move/clear, send/compose/draft, label/settings mutation, uploads and sharing/permissions edits from its initial read sample. **That read-only product boundary is superseded by the confirmed broad end-user read/write direction.** Section 9 begins representative write inventory; it does not approve those actions, exact permissions or any live use. Administration, impersonation, domain-wide delegation, service-account credentials and unattended service-account actions are not authorized by end-user product direction.

Full `tasks`, `calendar`, `calendar.events`, `drive`, `drive.file`, `documents`, `spreadsheets`, Gmail send/compose/modify/labels/settings scopes and `https://mail.google.com/` remain unapproved; some are now represented in the annex as metadata, not requested permissions. `drive.file` is non-sensitive per [G3] but write-capable and not a drop-in substitute for all-file read metadata. Likewise `gmail.labels` permits edits [G6]. Lower classification does not justify adding either.

The entire upstream catalog is not certified here. Static service maps (`auth/scopes.py:231–278`) additionally enumerate chat, forms, slides, contacts, search and appscript. Slides now has a representative annex sample; the other services, additional tools within sampled apps, dynamic/action-based scopes and full data flows remain audit work, not product exclusions. End-user identity is the only candidate principal model.

## 6. Upstream defaults and filtering are not acceptance

`core/tool_registry.py:91–94` enables all tools when no explicit set exists. `:160–245` filters tier, OAuth login, read-only and granular permission metadata; granular permission filtering deliberately does not expand hierarchy. Metadata absence is not a guaranteed rejection there: filtering checks are conditional on a nonempty `_required_google_scopes`. This is not proof of actual granted scopes, safe startup or no auth fallback.

`auth/scopes.py:319–382` unions base scopes, defaults an unspecified tool-family list to **all** families, and computes `SCOPES` at module scope. `_READ_ONLY_MODE` starts false (`:285` vicinity). Even its read-only family union can include unrelated/broad access; for example Sheets includes Drive read. Do not import this module to extract metadata, copy its defaults into configuration, or treat a family/tier flag as a supported-tool allowlist.

## 7. Separate approval, verification and cloud-inference gates

1. Review/select individual user features, tools, data boundaries and principal model; approve exact upfront scope union and explicit identity needs. Retain disabled config until separately authorized enablement.
2. Independently implement/audit strict behavior, exact destination ceilings and required metadata for each newly selected tool. The one Tasks-list sample does not generalize to other read tools. Full production application composition/startup and live acceptance remain open.
3. Supply genuine application registration/consent metadata and test-user setup; determine applicable Google verification requirements. [G3–G6] distinguish sensitive/restricted scopes; restricted Drive/Gmail docs explicitly say server storage **or transmission** of restricted-scope data requires a security assessment. No exemption, completed assessment or release eligibility is established here.
4. **Cloud inference/data egress is a separate decision.** Before sending messages, file/document contents, cells, event/task data, comments or identifiers to a model/provider, review destinations, logs/caches, retention, subprocessors, user disclosure/consent and applicable Google user-data/limited-use rules. OAuth read access does not itself approve model transmission or training. No provider/model-policy compliance determination is made in this scope inventory. Resolve restricted-data assessment obligations against the actual data flow before enabling such use.
5. Keep account/live tests separately authorized; no Google identity/token/API request was made for this inventory. Reading public developer documentation does not satisfy live verification gates.

## 8. Primary public Google sources actually fetched

Fetched 2026-11-28; classifications above are limited to what the returned primary text explicitly establishes. URLs are documentation only.

- **[G1] Tasks scopes:** <https://developers.google.com/workspace/tasks/auth> — `tasks.readonly`: “View your tasks”; no sensitivity tier supplied.
- **[G2] Calendar scopes:** <https://developers.google.com/workspace/calendar/api/auth> — `calendar.readonly`: see/download accessible calendars; narrower alternatives listed, no sensitivity tier supplied.
- **[G3] Drive scopes:** <https://developers.google.com/workspace/drive/api/guides/api-specific-auth> — `drive.readonly` explicitly Restricted; `drive.file` non-sensitive, selected-file and write-capable; server storage/transmission security-assessment warning.
- **[G4] Docs scopes:** <https://developers.google.com/workspace/docs/api/auth> — `documents.readonly` Sensitive, `drive.readonly` Restricted; verification/assessment definitions.
- **[G5] Sheets scopes:** <https://developers.google.com/workspace/sheets/api/scopes> — `spreadsheets.readonly` Sensitive; spreadsheet-not-tab boundary; Drive scope tiers.
- **[G6] Gmail scopes:** <https://developers.google.com/workspace/gmail/api/auth/scopes> — `gmail.readonly` Restricted, `gmail.labels` non-sensitive and edit-capable; restricted server storage/transmission assessment warning.
- **[G7] Google OpenID Connect:** <https://developers.google.com/identity/openid-connect/openid-connect> — explicit `openid email` identity request and email/profile claim semantics. Retrieved text was capped at 32 KiB; relevant scope-parameter and claim descriptions were present. Documentation examples mentioning account/token endpoints were read only; those endpoints were not called.

Bounded method/evidence report: [`scratch/google-scope-inventory.md`](../scratch/google-scope-inventory.md). No tests rerun, no approval inferred, no commit.

## 9. Initial representative read/write annex — not exhaustive or a final scope union

Added 2026-11-29 following confirmation of broad **end-user read and write** product direction across Gmail, Calendar, Drive, Docs, Sheets, Tasks and the wider suite, including Slides. This supersedes the earlier read-only feature-selection boundary, **not** OAuth approval, supported-tool status or live enablement. Every annex tool is a future candidate (F); no strict sample is repeated here: **only `list_task_lists` has historical strict-runtime test evidence**. No annex tool was runtime-tested in this pass.

The historical section 3 read table is retained as the initial read sample; Slides `get_presentation` adds one representative read entry below. Each app has 2–3 representative write tool IDs. These are static decorated function IDs, not assertions that every action or option is safe or supported. Paths/lines below are relative to the pinned upstream checkout described in section 2.

| App directory | Exact tool ID | Literal decorator `scopes` expression | Kind | Static decorator/function evidence |
|---|---|---|---|---|
| gtasks | `manage_task_list` | `'tasks'` | Write | `gtasks/tasks_tools.py:279–281` |
| gtasks | `manage_task` | `'tasks'` | Write | `gtasks/tasks_tools.py:831–833` |
| gcalendar | `manage_event` | `'calendar_events'` | Write | `gcalendar/calendar_tools.py:918–919` |
| gcalendar | `manage_out_of_office` | `'calendar_events'` | Write | `gcalendar/calendar_tools.py:1478–1479` |
| gcalendar | `manage_calendar` | `'calendar'` | Write | `gcalendar/calendar_tools.py:2173–2174` |
| gdrive | `create_drive_folder` | `'drive_file'` | Write | `gdrive/drive_tools.py:996–997` |
| gdrive | `create_drive_file` | `'drive_file'` | Write | `gdrive/drive_tools.py:1034–1035` |
| gdrive | `update_drive_file` | `'drive_file'` | Write | `gdrive/drive_tools.py:1975–1976` |
| gdocs | `create_doc` | `'docs_write'` | Write | `gdocs/docs_tools.py:571–572` |
| gdocs | `modify_doc_text` | `'docs_write'` | Write | `gdocs/docs_tools.py:735–736` |
| gdocs | `batch_update_doc` | `'docs_write'` | Write | `gdocs/docs_tools.py:1416–1417` |
| gsheets | `modify_sheet_values` | `'sheets_write'` | Write | `gsheets/sheets_tools.py:392–393` |
| gsheets | `create_spreadsheet` | `'sheets_write'` | Write | `gsheets/sheets_tools.py:1555–1556` |
| gsheets | `create_sheet` | `'sheets_write'` | Write | `gsheets/sheets_tools.py:1628–1629` |
| gmail | `send_gmail_message` | `['gmail_read', GMAIL_SEND_SCOPE]` | Write | `gmail/gmail_tools.py:2621–2622` |
| gmail | `draft_gmail_message` | `GMAIL_COMPOSE_SCOPE` | Write | `gmail/gmail_tools.py:3289–3290` |
| gmail | `modify_gmail_message_labels` | `GMAIL_MODIFY_SCOPE` | Write | `gmail/gmail_tools.py:4583–4584` |
| gslides | `create_presentation` | `'slides'` | Write | `gslides/slides_tools.py:45–46` |
| gslides | `batch_update_presentation` | `'slides'` | Write | `gslides/slides_tools.py:173–174` |
| gslides | `get_presentation` | `'slides_read'` | Read | `gslides/slides_tools.py:90–91` |

Literal scope resolution below was obtained by Python stdlib `ast` parsing of source text, never importing or executing upstream. Quoted strings denote group keys; uppercase identifiers denote direct scope constants. Lists require the union of their entries. `auth/service_decorator.py:680–689` resolves groups and passes through other literal scopes. No sensitivity tier is newly established for these write scopes.

| Literal group / constant in expression | Constant | Actual OAuth scope | Resolution evidence |
|---|---|---|---|
| `'calendar'` | `CALENDAR_SCOPE` | `https://www.googleapis.com/auth/calendar` | `auth/service_decorator.py:641`; `auth/scopes.py:19` |
| `'calendar_events'` | `CALENDAR_EVENTS_SCOPE` | `https://www.googleapis.com/auth/calendar.events` | `auth/service_decorator.py:643`; `auth/scopes.py:21` |
| `'docs_write'` | `DOCS_WRITE_SCOPE` | `https://www.googleapis.com/auth/documents` | `auth/service_decorator.py:639`; `auth/scopes.py:30` |
| `'drive_file'` | `DRIVE_FILE_SCOPE` | `https://www.googleapis.com/auth/drive.file` | `auth/service_decorator.py:636`; `auth/scopes.py:26` |
| `'gmail_read'` | `GMAIL_READONLY_SCOPE` | `https://www.googleapis.com/auth/gmail.readonly` | `auth/service_decorator.py:626`; `auth/scopes.py:33` |
| `'sheets_write'` | `SHEETS_WRITE_SCOPE` | `https://www.googleapis.com/auth/spreadsheets` | `auth/service_decorator.py:646`; `auth/scopes.py:51` |
| `'slides'` | `SLIDES_SCOPE` | `https://www.googleapis.com/auth/presentations` | `auth/service_decorator.py:657`; `auth/scopes.py:61` |
| `'slides_read'` | `SLIDES_READONLY_SCOPE` | `https://www.googleapis.com/auth/presentations.readonly` | `auth/service_decorator.py:658`; `auth/scopes.py:62` |
| `'tasks'` | `TASKS_SCOPE` | `https://www.googleapis.com/auth/tasks` | `auth/service_decorator.py:660`; `auth/scopes.py:65` |
| `GMAIL_COMPOSE_SCOPE` | `GMAIL_COMPOSE_SCOPE` | `https://www.googleapis.com/auth/gmail.compose` | `auth/scopes.py:35` (direct constant, not a group) |
| `GMAIL_MODIFY_SCOPE` | `GMAIL_MODIFY_SCOPE` | `https://www.googleapis.com/auth/gmail.modify` | `auth/scopes.py:36` (direct constant, not a group) |
| `GMAIL_SEND_SCOPE` | `GMAIL_SEND_SCOPE` | `https://www.googleapis.com/auth/gmail.send` | `auth/scopes.py:34` (direct constant, not a group) |

**Remaining audit work:** exhaustive decorated-tool discovery, dynamic/action-dependent scopes (including Apps Script), wrapper/decorator behavior and metadata gaps, per-action data flows, destructive/send/share confirmations, actual-grant admission, sensitivity/verification requirements, and exact feature-specific OAuth unions with separately selected identity scopes. Chat, Forms, Contacts, Search and Apps Script remain wider-suite audit work; Slides here is only a three-tool sample. Full service maps, scope hierarchy and defaults must not be inherited as approval. Broad Drive or write grants do not by themselves authorize every tool. No final consent union is calculated from this annex and none should be requested from it.

This is local static documentation work only: no network, installs, accounts, keychains, tests, source/config/runtime/production/spec/plan changes, scope/permission approval, activation or commit. See the extraction record in [`scratch/google-readwrite-inventory.md`](../scratch/google-readwrite-inventory.md).
