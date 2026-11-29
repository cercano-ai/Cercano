# Google Workspace feature/tool/scope inventory — UNAPPROVED

Review draft, 2026-11-28. **No approval, enablement, sign-in authorization, or support commitment.** This is a concrete initial end-user read-oriented selection for Tasks, Calendar, Drive, Docs, Sheets and Gmail, not the full upstream catalog. Unlisted features are outside this draft, not permanently excluded from the product.

## 1. Status and authority

- **Implemented/tested strict subset: `list_task_lists` only**, an unactivated experimental Tasks-list sample. Current evidence includes the actual policy-bound resource-only factory and Go Lifecycle-owned runtime/catalog, with opted-in normal/race offline integration and independent cancellation re-review. The ceiling remains Tasks v1, exactly `tasks.readonly`; final cold review records 48 strict tests and one allowed local IPv6 capability bind (not outbound). Those are historical results, not tests rerun for this inventory. `list_tasks` (listing individual tasks) is **not** that sample.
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

## 3. Exact candidate tool IDs → literal required scope groups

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

### App-level scope unions and breadth to review

- **Tasks:** `https://www.googleapis.com/auth/tasks.readonly`. Google describes this as “View your tasks” [G1]; it is broader than just listing task-list containers. Existing strict sample destination enforcement is GET Tasks-list only; the same grant does not authorize exposing other endpoints/tools in the host policy.
- **Calendar:** `https://www.googleapis.com/auth/calendar.readonly`. Google describes access to see/download any accessible calendar [G2], not just a selected calendar or free/busy. Narrower event/calendar-list scopes exist, but substituting them requires a separate metadata/behavior review; this draft records the pin faithfully.
- **Drive:** `https://www.googleapis.com/auth/drive.readonly`. View/download **all** user-accessible Drive files [G3], not only app-selected files. Read-only is broad data access and restricted.
- **Docs:** `https://www.googleapis.com/auth/documents.readonly` **plus** `https://www.googleapis.com/auth/drive.readonly`. The multi-service decorators explicitly require both. This feature therefore carries restricted Drive scope even though the Docs-only scope is sensitive. `get_doc_content` describes support for Drive files such as `.docx`; `get_doc_as_markdown` has `include_comments=True` by default (`gdocs/docs_tools.py:2824–2846`). Those data paths/options require future review, not silent coverage by a “Docs read” label.
- **Sheets:** `https://www.googleapis.com/auth/spreadsheets.readonly` for the two selected tools only. The broad upstream read-only **service** map also adds `drive.readonly`; those selected per-tool decorators do **not**. Do not inherit it. Google states scopes apply to the spreadsheet file, not one tab [G5]. Spreadsheet discovery by Drive is not selected here.
- **Gmail:** `https://www.googleapis.com/auth/gmail.readonly`. Google describes viewing messages and settings [G6]; selecting only label listing would still request the pin's broad read grant unless separately redesigned. Sending, drafting, label mutation and settings changes are not selected.

If all six apps were eventually selected unchanged, the hypothetical API union is exactly the six distinct OAuth URLs in section 2. This is a review calculation, **not** a configured/requested scope set; identity is separate below. Selecting only the strict sample would use only `tasks.readonly` at the API layer.

## 4. Explicit identity selection, never implicit defaults

| Identity purpose | Explicit scope spelling | Upstream evidence / review disposition |
|---|---|---|
| OIDC subject/identity | `openid` | `OPENID_SCOPE`, `auth/scopes.py:18`; explicitly selected only if identity flow approved |
| Email claim/account identification | `email` (Google OIDC spelling); upstream constant is `https://www.googleapis.com/auth/userinfo.email` | `auth/scopes.py:16`; [G7] documents `openid email`, and email/email_verified claims. Document and validate the spelling/normalization used by a future integration; do not blindly add both spellings or rely on string equality across aliases |
| Profile/name/photo | `profile`; upstream constant `https://www.googleapis.com/auth/userinfo.profile` | `auth/scopes.py:17`; **not selected** by this candidate; no established need |

Upstream `BASE_SCOPES` includes email, profile and openid; `PROTOCOL_AUTH_SCOPES` includes userinfo.email and openid (`auth/scopes.py:145–148`). These are upstream behavior, **not Cercano defaults or approval**. [G7] establishes identity semantics, not a sensitivity-tier table; identity sensitivity classification is **unverified in this bounded review**. Email permission does not grant mailbox access. Identity does not authorize impersonation or domain-wide access.

## 5. Excluded actions and unsupported service groups

No initial selection includes create/update/delete/move/clear, send/compose/draft, mutation of labels/settings, uploads, sharing/permissions/ACL edits, administration, impersonation, domain-wide delegation, service-account credentials or unattended service-account actions. Writes are excluded from this draft rather than permanently ruled out of the product. End-user identity is the only candidate principal model.

Explicitly **not selected** scope families include full `tasks`, `calendar`, `calendar.events`, `drive`, `drive.file`, `documents`, `spreadsheets`, Gmail send/compose/modify/labels/settings scopes, and `https://mail.google.com/`. `drive.file` is non-sensitive per [G3] but permits writes and selected-file access; it is not a drop-in read-only substitute for the pinned tools' all-file read metadata. Likewise `gmail.labels` permits edits [G6]. Do not add either just because classification is lower.

The entire upstream catalog is not certified here. Static `TOOL_SCOPES_MAP`/`TOOL_READONLY_SCOPES_MAP` (`auth/scopes.py:231–278`) additionally enumerate **chat, forms, slides, contacts, search and appscript**. None is selected/supported by this inventory; their full group expansions, data flows and sensitivity tiers are **not audited/verified here**. Slides `get_presentation` remains an older audit candidate, not an initial selected feature in this six-app draft. Other read-only tools within the six apps are also excluded unless individually listed above. No full-catalog annex is asserted: dynamic/action-based decorators (for example Apps Script) make a flat name/decorator grep an unreliable complete scope inventory.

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
