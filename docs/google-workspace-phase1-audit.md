# Google Workspace Phase 1 — source audit

Date: 2026-11-28. Source review only; upstream runtime acceptance is **not run**.
Evidence: completed audit task `task_2ab34edab628ddfb26330e65d24e2dc7`, retrieved by the parent conversation. A documentation worker could not access that conversation-scoped result; this record supersedes its missing-evidence placeholder.

## Pin and prerequisites

Repository: https://github.com/taylorwilsdon/google_workspace_mcp
Pinned revision: `6df4ad5a9fd1209f1e946c12cdffa64226b5f694` (audit's public read-only `git ls-remote HEAD` result).
Upstream declares version 2.7.1, MIT licensing, Python >=3.11, FastMCP >=4.1.2 and Google API/auth dependencies (`pyproject.toml:12–32`). Preserve upstream license/notices when distributing a patch. Dependency resolution is not pinned merely by pinning source; compatibility remains untested.

The audit reported local Python 3.14.6 and no `uv`; neither dependency readiness nor installation was established. No upstream installation/execution or Google account access occurred. `uv` is optional tooling, not an intrinsic runtime requirement.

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

## Executable acceptance — NOT RUN

Required cases: missing/partial grants; invalid/expired/revoked tokens; account/subject/session mismatch; cache expiry; reconnect/disconnect races; rejection of alternate credentials; traps proving login/refresh/store paths are not used; no credential/OAuth-state writes or token leakage; no unsafe request replay. Source review does not satisfy this gate. Runtime/dependency readiness and genuine application metadata remain prerequisites.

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
