# Google Workspace scope classifications — Phase 6, UNAPPROVED

Evidence review date: **2026-11-29**. Documentation only; **no live consent, scope approval, enablement, or compliance determination**.

## 1. Boundary and historical evidence

Inputs inspected: [scope inventory](google-workspace-scope-inventory.md), and `verification/google-workspace-inventory/{README.md,REPORT.md,inventory.json}`. The static inventory records upstream pin `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`, 118 tools, 83 seven-app candidates plus the one historical Tasks-list sample, and a **20-scope known lower-bound union**. Every tool's scope and method/destination completeness remains unknown. This document classifies those exact 20 scope strings, not every conceivable scope for these apps or the wider suite. Cross-service Drive scopes, comment tools, Gmail labels and settings are included; the older representative annex alone would miss some of them.

Historical claims are not new verification: the original inventory records public fetches dated 2026-11-28, selected read-scope classifications, Calendar/Tasks/identity unknowns, and historical strict-runtime results only for `list_task_lists`. The later generated inventory deliberately leaves all per-tool classifications unknown. Neither artifact was regenerated or edited here; classification evidence below is a separate, newly fetched public-document layer, not a resolution of tool-level completeness or runtime enforcement.

## 2. Newly fetched primary public sources

All successful sources below were fetched in this run on 2026-11-29 using public documentation only. IDs in the tables identify the exact URL; quotations preserve returned wording with whitespace normalized. No account, authorization, token, userinfo, discovery, or resource API endpoint was called. Scope URI strings below are identifiers, not fetched endpoints.

| ID | Exact public documentation URL | Classification evidence in returned text |
|---|---|---|
| C | https://developers.google.com/workspace/calendar/api/auth | Table headed “Scope Meaning”; no per-scope sensitivity labels. |
| T | https://developers.google.com/workspace/tasks/auth | Table headed “Scopes Meaning”; no per-scope sensitivity labels. |
| D | https://developers.google.com/workspace/drive/api/guides/api-specific-auth | Explicit headings “Non-sensitive scopes”, “Sensitive scopes”, “Restricted scopes”. |
| O | https://developers.google.com/workspace/docs/api/auth | Usage column explicitly labels `documents` and `documents.readonly` “Sensitive”. |
| S | https://developers.google.com/workspace/sheets/api/scopes | Usage column explicitly labels both spreadsheet scopes “Sensitive”. |
| P | https://developers.google.com/workspace/slides/api/scopes | Usage column explicitly labels both presentation scopes “Sensitive”. |
| G | https://developers.google.com/workspace/gmail/api/auth/scopes | Explicit headings “Non-sensitive scopes”, “Sensitive scopes”, “Restricted scopes”. |
| I | https://developers.google.com/identity/openid-connect/openid-connect | Identity scope/claim semantics, no sensitivity-tier table in returned text; response capped at 32 KiB. |
| A | https://developers.google.com/identity/protocols/oauth2/scopes | General scope catalog, response capped at 32 KiB; not a per-scope tier table. |

Source A states: “Sensitive scopes require review by Google and have a sensitive indicator on the Google Cloud Console's OAuth consent screen configuration page.” This is not evidence that an unlabeled public row is non-sensitive. No console was accessed. Unknown below means **not established by the fetched evidence**, not non-sensitive, exempt, or safe.

## 3. Exact seven-app API scopes: classifications and quotations

The full URLs are intentional: no alias, implied hierarchy, or family default substitutes for these inventory strings. Each quoted description is the row for that scope; the evidence column specifies its explicit tier heading/Usage label, or its absence.

| Exact OAuth scope | Result | Source and quoted row evidence |
|---|---|---|
| `https://www.googleapis.com/auth/calendar` | **Unknown** | C: “See, edit, share, and permanently delete all the calendars you can access using Google Calendar.” Meaning only, no tier. |
| `https://www.googleapis.com/auth/calendar.events` | **Unknown** | C: “View and edit events on all your calendars.” Meaning only, no tier. |
| `https://www.googleapis.com/auth/calendar.readonly` | **Unknown** | C: “See and download any calendar you can access using your Calendar.” Meaning only, no tier. |
| `https://www.googleapis.com/auth/documents` | **Sensitive** | O: “See, edit, create, and delete all your Google Docs documents.” Usage: “Sensitive”. |
| `https://www.googleapis.com/auth/documents.readonly` | **Sensitive** | O: “See all your Google Docs documents.” Usage: “Sensitive”. |
| `https://www.googleapis.com/auth/drive` | **Restricted** | D, under “Restricted scopes”: “View and manage all your Drive files.” |
| `https://www.googleapis.com/auth/drive.file` | **Non-sensitive** | D, under “Non-sensitive scopes”: “Create new Drive files, or modify existing files, that you open with an app or that the user shares with an app while using the Google Picker API or the app's file picker.” |
| `https://www.googleapis.com/auth/drive.readonly` | **Restricted** | D, under “Restricted scopes”: “View and download all your Drive files.” |
| `https://www.googleapis.com/auth/gmail.compose` | **Restricted** | G, under “Restricted scopes”: “Manage drafts and send emails.” |
| `https://www.googleapis.com/auth/gmail.labels` | **Non-sensitive** | G, under “Non-sensitive scopes”: “See and edit your email labels.” |
| `https://www.googleapis.com/auth/gmail.modify` | **Restricted** | G, under “Restricted scopes”: “Read, compose, and send emails from your Gmail account.” The row adds that immediate permanent deletion bypassing trash is not allowed. |
| `https://www.googleapis.com/auth/gmail.readonly` | **Restricted** | G, under “Restricted scopes”: “View your email messages and settings.” |
| `https://www.googleapis.com/auth/gmail.send` | **Sensitive** | G, under “Sensitive scopes”: “Send email on your behalf.” |
| `https://www.googleapis.com/auth/gmail.settings.basic` | **Restricted** | G, under “Restricted scopes”: “See, edit, create, or change your email settings and filters in Gmail.” |
| `https://www.googleapis.com/auth/presentations` | **Sensitive** | P: “See, edit, create, and delete all your Google Slides presentations.” Usage: “Sensitive”. |
| `https://www.googleapis.com/auth/presentations.readonly` | **Sensitive** | P: “See all your Google Slides presentations.” Usage: “Sensitive”. |
| `https://www.googleapis.com/auth/spreadsheets` | **Sensitive** | S: “See, edit, create, and delete all your Google Sheets spreadsheets.” Usage: “Sensitive”. |
| `https://www.googleapis.com/auth/spreadsheets.readonly` | **Sensitive** | S: “See all your Google Sheets spreadsheets.” Usage: “Sensitive”. |
| `https://www.googleapis.com/auth/tasks` | **Unknown** | T: “Create, edit, organize, and delete all your tasks.” Meaning only, no tier. |
| `https://www.googleapis.com/auth/tasks.readonly` | **Unknown** | T: “View your tasks.” Meaning only, no tier. |

Summary of these 20 exact strings: **6 restricted, 7 sensitive, 2 non-sensitive, 5 unknown**. These are scope classifications, not a classification or approval of the overall application. Docs/Sheets/Slides pages call `drive.file` “Recommended”; the non-sensitive conclusion here uses D's explicit heading, not that recommendation alone. Non-sensitive scopes can write, delete or send data; the tier is not an action safety rating.

## 4. Identity: explicit selection and spelling, separate from API union

The original inventory records upstream constants for the URI spellings; those are historical source findings, not a new upstream extraction. I newly establishes: “The scope parameter must begin with the openid value and then include the profile value, the email value, or both.” It also states: “If the email scope value is present, the ID token includes email and email_verified claims.” These quotations establish semantics, **not sensitivity tiers**.

| Exact spelling to review | Tier established in this run | Engineering disposition |
|---|---|---|
| `openid` | **Unknown** | Candidate only if an identity flow is explicitly selected; no implicit default. |
| `email` | **Unknown** | Candidate for account email only if needed; I quotation above. Does not grant mailbox access. |
| `https://www.googleapis.com/auth/userinfo.email` | **Unknown** | Upstream spelling recorded in original inventory; A returned “See your primary Google Account email address”. Do not add alongside `email` merely because both spellings occur. |
| `profile` | **Unknown** | Not selected by this engineering candidate. I: “If the profile scope value is present, the ID token might (but is not guaranteed to) include the user's default profile claims.” |
| `https://www.googleapis.com/auth/userinfo.profile` | **Unknown** | Historical upstream spelling; no explicit tier/row evidence obtained in the capped responses. Not selected. |

Do not infer non-sensitive from common login usage, token language (“ID tokens are sensitive”), or absence of a label. Validate any future normalization of OIDC versus URI spellings and actual grants explicitly; this review does not prove alias equivalence for admission checks. Identity does not authorize impersonation, administration, or domain-wide delegation.

## 5. Draft upfront engineering union — do not request it

**Engineering candidate only:** for discussion of the entire currently inventoried seven-app candidate catalog unchanged, use the **20 exact API URLs in section 3** as `U_known_API`, matching `inventory.json`'s `candidate_scope_union_lower_bound`. A separately selected identity option would be `I_candidate = {openid, email}`, with `profile` and both URI aliases excluded from this draft spelling choice. Thus the draft discussion set is `U_known_API ∪ I_candidate` (22 strings), or just `U_known_API` if no identity flow is selected. This is not approval of identity needs or an implementation prescription.

**This is an exact enumeration of known strings, not proof of an exact sufficient/minimal consent set.** Conservative helper unions, the dynamic Gmail filter check, unknown scope completeness, and unresolved per-action behavior prevent that conclusion. Do not remove read scopes merely because a write scope appears broader; do not inherit upstream base/family defaults, add `https://mail.google.com/`, or include deferred wider services. `drive.file` cannot silently substitute for all-file access. Selecting fewer features requires recalculating their reviewed individual-tool union, not requesting all 20 by default.

After feature/action/principal/data-boundary review and explicit scope approval, the selected exact union, including only separately approved identity scopes, would be requested **upfront at connection/consent**, not silently expanded during tool invocation. No selection authorizes no scopes. Actual granted scopes and fail-closed individual-tool metadata remain separate admission requirements. No live request or consent approval is made here; tools remain disabled/unapproved.

## 6. Verification and compliance limits

D and G newly state: “If you store restricted scope data on servers (or transmit), then you must go through a security assessment.” They define restricted scopes as requiring restricted-scope OAuth app verification; O/S/P also describe sensitive/restricted verification requirements. D additionally limits restricted Drive use to specified application categories. These are public requirements/warnings, **not findings that this application qualifies, has an exemption, or has completed verification or assessment**.

Before enablement, separately resolve actual application registration, audience/test-user conditions, exact granted scopes, least privilege, action confirmations, destination enforcement, storage/transmission, logs/caches, retention, subprocessors and applicable Google user-data/limited-use obligations. Cloud inference or other model/provider egress requires its own data-flow and policy review; OAuth permission does not authorize training or transmission by itself. No overall Google-policy compliance, release eligibility, provider/model compliance, or security-assessment outcome can be concluded from scope labels.

Only the two Phase-6 documentation files were written. No runtime preparation, installs, source/config/plan/spec edits, tests, credentials/account access, paid services, activation or commit were performed. Fetch limitations and the unsuccessful documentation probe are recorded in [the bounded evidence log](../scratch/google-scope-classifications.md).
