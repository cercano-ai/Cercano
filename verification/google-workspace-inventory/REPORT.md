# Pinned Google Workspace static inventory

Pin: `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. **Not runtime support or approved consent.**

Counts:
```json
{
  "total": 118,
  "by_service": {
    "core": 1,
    "gappsscript": 11,
    "gcalendar": 7,
    "gchat": 6,
    "gcontacts": 8,
    "gdocs": 19,
    "gdrive": 16,
    "gforms": 6,
    "gmail": 14,
    "gsearch": 2,
    "gsheets": 16,
    "gslides": 6,
    "gtasks": 6
  },
  "by_disposition": {
    "candidate-seven-app": 83,
    "deferred-wider-service": 33,
    "excluded-auth-admin-impersonation": 1,
    "historical-implemented-sample": 1
  },
  "dynamic_scope_tools": 3,
  "scope_completeness_unknown": 118,
  "method_destination_completeness_unknown": 118,
  "scope_classification_unknown": 118
}
```

All citations are relative to `scratch/google-upstream-runtime/upstream/`.
Machine-readable per-tool scope/decorator, helper, call, method, URL and effect evidence: `inventory.json`.
Flags indicate source calls, not proven effects; absent evidence means unknown, never safe/read-only.
Scope unions are conservative lower bounds, not exact grants. Google sensitive/restricted classifications are unknown.

| Tool | Service | Disposition | Scope aliases resolved (union) | Dynamic | Source |
|---|---|---|---|---|---|
| start_google_auth | core | excluded-auth-admin-impersonation | unknown/none established | False | core/server.py:1125 |
| generate_trigger_code | gappsscript | deferred-wider-service | unknown/none established | False | gappsscript/apps_script_tools.py:1590 |
| get_script_activity | gappsscript | deferred-wider-service | script.projects.readonly | False | gappsscript/apps_script_tools.py:1310 |
| get_script_project | gappsscript | deferred-wider-service | drive.readonly, script.projects.readonly | True | gappsscript/apps_script_tools.py:230 |
| get_script_version | gappsscript | deferred-wider-service | script.projects.readonly | False | gappsscript/apps_script_tools.py:1201 |
| list_script_deployments | gappsscript | deferred-wider-service | script.deployments.readonly | False | gappsscript/apps_script_tools.py:822 |
| manage_deployment | gappsscript | deferred-wider-service | script.deployments | False | gappsscript/apps_script_tools.py:704 |
| manage_script_content | gappsscript | deferred-wider-service | script.projects | False | gappsscript/apps_script_tools.py:372 |
| manage_script_project | gappsscript | deferred-wider-service | drive, script.projects | True | gappsscript/apps_script_tools.py:1008 |
| manage_script_trigger | gappsscript | deferred-wider-service | script.deployments.readonly, script.projects, script.scriptapp | False | gappsscript/apps_script_tools.py:1834 |
| manage_script_version | gappsscript | deferred-wider-service | script.projects | False | gappsscript/apps_script_tools.py:1089 |
| run_script_function | gappsscript | deferred-wider-service | script.deployments.readonly, script.external_request | False | gappsscript/apps_script_tools.py:604 |
| get_events | gcalendar | candidate-seven-app | calendar.readonly | False | gcalendar/calendar_tools.py:128 |
| list_calendars | gcalendar | candidate-seven-app | calendar.readonly | False | gcalendar/calendar_tools.py:62 |
| manage_calendar | gcalendar | candidate-seven-app | calendar | False | gcalendar/calendar_tools.py:2174 |
| manage_event | gcalendar | candidate-seven-app | calendar.events | False | gcalendar/calendar_tools.py:919 |
| manage_focus_time | gcalendar | candidate-seven-app | calendar.events | False | gcalendar/calendar_tools.py:1931 |
| manage_out_of_office | gcalendar | candidate-seven-app | calendar.events | False | gcalendar/calendar_tools.py:1479 |
| query_freebusy | gcalendar | candidate-seven-app | calendar.readonly | False | gcalendar/calendar_tools.py:2058 |
| create_reaction | gchat | deferred-wider-service | chat.messages | False | gchat/chat_tools.py:616 |
| download_chat_attachment | gchat | deferred-wider-service | chat.messages.readonly | False | gchat/chat_tools.py:661 |
| get_messages | gchat | deferred-wider-service | chat.messages.readonly, contacts.readonly | False | gchat/chat_tools.py:150 |
| list_spaces | gchat | deferred-wider-service | chat.spaces.readonly, contacts.readonly | False | gchat/chat_tools.py:68 |
| search_messages | gchat | deferred-wider-service | chat.messages.readonly, contacts.readonly | False | gchat/chat_tools.py:399 |
| send_message | gchat | deferred-wider-service | chat.messages | False | gchat/chat_tools.py:289 |
| get_contact | gcontacts | deferred-wider-service | contacts.readonly | False | gcontacts/contacts_tools.py:619 |
| get_contact_group | gcontacts | deferred-wider-service | contacts.readonly | False | gcontacts/contacts_tools.py:1131 |
| list_contact_groups | gcontacts | deferred-wider-service | contacts.readonly | False | gcontacts/contacts_tools.py:1060 |
| list_contacts | gcontacts | deferred-wider-service | contacts.readonly | False | gcontacts/contacts_tools.py:574 |
| manage_contact | gcontacts | deferred-wider-service | contacts | False | gcontacts/contacts_tools.py:736 |
| manage_contact_group | gcontacts | deferred-wider-service | contacts | False | gcontacts/contacts_tools.py:1512 |
| manage_contacts_batch | gcontacts | deferred-wider-service | contacts | False | gcontacts/contacts_tools.py:1205 |
| search_contacts | gcontacts | deferred-wider-service | contacts.readonly | False | gcontacts/contacts_tools.py:664 |
| batch_update_doc | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:1417 |
| create_doc | gdocs | candidate-seven-app | documents, drive.file | False | gdocs/docs_tools.py:572 |
| create_table_with_data | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:2149 |
| debug_table_structure | gdocs | candidate-seven-app | documents.readonly | False | gdocs/docs_tools.py:2267 |
| export_doc_to_pdf | gdocs | candidate-seven-app | drive.file | False | gdocs/docs_tools.py:2376 |
| find_and_replace_doc | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:1065 |
| get_doc_as_markdown | gdocs | candidate-seven-app | documents.readonly, drive.readonly | False | gdocs/docs_tools.py:2834 |
| get_doc_content | gdocs | candidate-seven-app | documents.readonly, drive.readonly | False | gdocs/docs_tools.py:266 |
| insert_doc_elements | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:1149 |
| insert_doc_image | gdocs | candidate-seven-app | documents, drive.readonly | False | gdocs/docs_tools.py:1248 |
| inspect_doc_structure | gdocs | candidate-seven-app | documents.readonly | False | gdocs/docs_tools.py:1763 |
| list_docs_in_folder | gdocs | candidate-seven-app | drive.readonly | False | gdocs/docs_tools.py:510 |
| list_document_comments | gdocs | candidate-seven-app | drive.readonly | False | core/comments.py:119 |
| manage_doc_tab | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:3077 |
| manage_document_comment | gdocs | candidate-seven-app | drive | False | core/comments.py:133 |
| modify_doc_text | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:736 |
| search_docs | gdocs | candidate-seven-app | drive.readonly | False | gdocs/docs_tools.py:184 |
| update_doc_headers_footers | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:1339 |
| update_paragraph_style | gdocs | candidate-seven-app | documents | False | gdocs/docs_tools.py:2541 |
| check_drive_file_public_access | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:1853 |
| copy_drive_file | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:2853 |
| create_drive_file | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:1035 |
| create_drive_folder | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:997 |
| get_drive_file_content | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:460 |
| get_drive_file_download_url | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:597 |
| get_drive_file_permissions | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:1699 |
| get_drive_shareable_link | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:2410 |
| import_to_google_doc | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:1448 |
| import_to_google_sheets | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:1615 |
| import_to_google_slides | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:1535 |
| list_drive_items | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:846 |
| manage_drive_access | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:2478 |
| search_drive_files | gdrive | candidate-seven-app | drive.readonly | False | gdrive/drive_tools.py:173 |
| set_drive_file_permissions | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:2937 |
| update_drive_file | gdrive | candidate-seven-app | drive.file | False | gdrive/drive_tools.py:1976 |
| batch_update_form | gforms | deferred-wider-service | forms.body | False | gforms/forms_tools.py:539 |
| create_form | gforms | deferred-wider-service | forms.body | False | gforms/forms_tools.py:133 |
| get_form | gforms | deferred-wider-service | forms.body | False | gforms/forms_tools.py:214 |
| get_form_response | gforms | deferred-wider-service | forms.body | False | gforms/forms_tools.py:341 |
| list_form_responses | gforms | deferred-wider-service | forms.body | False | gforms/forms_tools.py:410 |
| set_publish_settings | gforms | deferred-wider-service | forms.body | False | gforms/forms_tools.py:286 |
| batch_modify_gmail_message_labels | gmail | candidate-seven-app | gmail.modify | False | gmail/gmail_tools.py:4752 |
| draft_gmail_message | gmail | candidate-seven-app | gmail.compose | False | gmail/gmail_tools.py:3290 |
| get_gmail_attachment_content | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:2324 |
| get_gmail_message_content | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:1850 |
| get_gmail_messages_content_batch | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:2095 |
| get_gmail_thread_content | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:3861 |
| get_gmail_threads_content_batch | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:3973 |
| list_gmail_filters | gmail | candidate-seven-app | gmail.settings.basic | False | gmail/gmail_tools.py:4348 |
| list_gmail_labels | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:4133 |
| manage_gmail_filter | gmail | candidate-seven-app | gmail.modify, gmail.settings.basic | True | gmail/gmail_tools.py:4434 |
| manage_gmail_label | gmail | candidate-seven-app | gmail.labels | False | gmail/gmail_tools.py:4227 |
| modify_gmail_message_labels | gmail | candidate-seven-app | gmail.modify | False | gmail/gmail_tools.py:4584 |
| search_gmail_messages | gmail | candidate-seven-app | gmail.readonly | False | gmail/gmail_tools.py:1748 |
| send_gmail_message | gmail | candidate-seven-app | gmail.readonly, gmail.send | False | gmail/gmail_tools.py:2622 |
| get_search_engine_info | gsearch | deferred-wider-service | cse | False | gsearch/search_tools.py:190 |
| search_custom | gsearch | deferred-wider-service | cse | False | gsearch/search_tools.py:32 |
| append_table_rows | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:1855 |
| create_sheet | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:1629 |
| create_spreadsheet | gsheets | candidate-seven-app | drive.file, spreadsheets | False | gsheets/sheets_tools.py:1556 |
| format_sheet_range | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:1029 |
| get_spreadsheet_info | gsheets | candidate-seven-app | spreadsheets.readonly | False | gsheets/sheets_tools.py:155 |
| list_sheet_tables | gsheets | candidate-seven-app | spreadsheets.readonly | False | gsheets/sheets_tools.py:1771 |
| list_spreadsheet_comments | gsheets | candidate-seven-app | drive.readonly | False | core/comments.py:160 |
| list_spreadsheets | gsheets | candidate-seven-app | drive.readonly | False | gsheets/sheets_tools.py:78 |
| manage_conditional_formatting | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:1150 |
| manage_named_range | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:3227 |
| manage_sheet_tab | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:2563 |
| manage_spreadsheet_comment | gsheets | candidate-seven-app | drive | False | core/comments.py:184 |
| modify_sheet_values | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:393 |
| move_sheet_rows | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:2833 |
| read_sheet_values | gsheets | candidate-seven-app | spreadsheets.readonly | False | gsheets/sheets_tools.py:241 |
| resize_sheet_dimensions | gsheets | candidate-seven-app | spreadsheets | False | gsheets/sheets_tools.py:2709 |
| batch_update_presentation | gslides | candidate-seven-app | presentations | False | gslides/slides_tools.py:174 |
| create_presentation | gslides | candidate-seven-app | presentations | False | gslides/slides_tools.py:46 |
| get_presentation | gslides | candidate-seven-app | presentations.readonly | False | gslides/slides_tools.py:91 |
| list_presentation_comments | gslides | candidate-seven-app | drive.readonly | False | core/comments.py:221 |
| manage_presentation_comment | gslides | candidate-seven-app | drive | False | core/comments.py:235 |
| render_page_to_image | gslides | candidate-seven-app | presentations.readonly | False | gslides/slides_tools.py:291 |
| get_task | gtasks | candidate-seven-app | tasks.readonly | False | gtasks/tasks_tools.py:596 |
| get_task_list | gtasks | candidate-seven-app | tasks.readonly | False | gtasks/tasks_tools.py:154 |
| list_task_lists | gtasks | historical-implemented-sample | tasks.readonly | False | gtasks/tasks_tools.py:98 |
| list_tasks | gtasks | candidate-seven-app | tasks.readonly | False | gtasks/tasks_tools.py:356 |
| manage_task | gtasks | candidate-seven-app | tasks | False | gtasks/tasks_tools.py:833 |
| manage_task_list | gtasks | candidate-seven-app | tasks | False | gtasks/tasks_tools.py:281 |

## Registration accounting (bounded syntax plus reviewed exceptions)

`registration_sites`: 115 syntactically recognized `.tool`, `.add_tool`, or `.register_tool` calls; not all registration paths.
The separate `registration_alias_paths` ledger below records six reviewed alias forwarding/application calls. These are wrapper plumbing, not six more named tools; total remains 118.
This pin-specific ledger is not a general callable-dataflow completeness proof.

- `core.server.tool`: bindings `core/server.py:448`; forwarding/application calls `core/server.py:450`, `core/server.py:453`, `core/server.py:463`, `core/server.py:467`. Named-tool contribution: **0**.
- `core.tool_registry.wrap_server_tool_method`: bindings `core/tool_registry.py:125`, `core/tool_registry.py:129`; forwarding/application calls `core/tool_registry.py:129`, `core/tool_registry.py:135`; wrapper installation `core/tool_registry.py:139`. Named-tool contribution: **0**.

## Known resolved scope union for seven apps (NOT consent approval)

- `https://www.googleapis.com/auth/calendar`
- `https://www.googleapis.com/auth/calendar.events`
- `https://www.googleapis.com/auth/calendar.readonly`
- `https://www.googleapis.com/auth/documents`
- `https://www.googleapis.com/auth/documents.readonly`
- `https://www.googleapis.com/auth/drive`
- `https://www.googleapis.com/auth/drive.file`
- `https://www.googleapis.com/auth/drive.readonly`
- `https://www.googleapis.com/auth/gmail.compose`
- `https://www.googleapis.com/auth/gmail.labels`
- `https://www.googleapis.com/auth/gmail.modify`
- `https://www.googleapis.com/auth/gmail.readonly`
- `https://www.googleapis.com/auth/gmail.send`
- `https://www.googleapis.com/auth/gmail.settings.basic`
- `https://www.googleapis.com/auth/presentations`
- `https://www.googleapis.com/auth/presentations.readonly`
- `https://www.googleapis.com/auth/spreadsheets`
- `https://www.googleapis.com/auth/spreadsheets.readonly`
- `https://www.googleapis.com/auth/tasks`
- `https://www.googleapis.com/auth/tasks.readonly`

## Extraction limits

- AST only; no upstream execution or imports
- Source-present named catalog, not runtime filtered catalog
- registration_sites counts attribute-call syntax only; registration_alias_paths audits known pin-specific forwarding/application exceptions, not arbitrary dataflow
- Helper closure is conservative; no instance-method or arbitrary callable dataflow resolution
- Flags are call-name indicators, not guaranteed execution or exhaustive effects
- HTTP methods cannot be inferred from discovery method names
- Unresolved metadata must fail closed; scope union is not consent approval
