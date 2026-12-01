"""Callable trusted resource-server bootstrap; no CLI, loader, or default policy."""
from . import policy_calendar_events as events
from . import policy_tasks_page as tasks_page
from . import policy_tasks_item as task_item
from .policy_tasks_calendar import CALENDAR_CREATE_BODY_LIMIT, GET_TASK, get_task_schema
from .upstream_strict import (
    ApprovedToolPolicy, TasksCreatePolicy, ToolSetPolicy, _policy, validate_policy,
)


def create_private_workspace_app(policy):
    """Fresh MCP inventory and lifespan, intended only behind private admission.

    No upstream main/configure/global server, OAuth provider or session store.
    Host must explicitly supply an approved policy; supported inventory remains
    pending production approval. HTTP metadata cannot create this capability.
    """
    policy = validate_policy(policy)  # reject before upstream imports
    from fastmcp import FastMCP
    # Inventory is selected by an exact trusted capability, never combined.
    # Both callables retain the pinned strict decorator's public signature and
    # invocation preflight; exposing manage_task_list does not approve its other
    # action branches.
    if type(policy) is ApprovedToolPolicy:
        from gtasks.tasks_tools import list_task_lists as selected_tool
    elif type(policy) is TasksCreatePolicy:
        from gtasks.tasks_tools import manage_task_list as selected_tool

    elif type(policy) is ToolSetPolicy:
        from importlib import import_module
        selected_tools = [getattr(import_module(t.rsplit('.', 1)[0]), t.rsplit('.', 1)[1])
                          for t in policy.tools]
    if type(policy) is not ToolSetPolicy:
        selected_tools = [selected_tool]

    from fastmcp.tools.function_tool import FunctionTool

    class StrictArgumentsTool(FunctionTool):
        async def run(self, arguments):
            # FunctionTool's Pydantic call adapter fills omitted defaults (and
            # may coerce inputs) before calling fn. Strict preflight must see
            # exactly the supplied keys: even task_list_id=None is inapplicable
            # to create. Keep the actual decorated callable, but let its
            # signature binding/preflight own argument validation.
            return self.convert_result(await self.fn(**arguments))

    server = FastMCP("Private Workspace", auth=None)
    for selected_tool in selected_tools:
        tool = StrictArgumentsTool.from_function(selected_tool)
        if selected_tool.__name__ == 'manage_task_list':
            # Discovery narrows only this explicit capability. This is metadata,
            # not a replacement callable or an alternative validation path.
            # Match policy_tasks_calendar.text(title, 1024, False): controls below
            # U+0020 are forbidden except TAB, LF and CR; whitespace is valid.
            tool.description = "Create a task list with a required title."
            tool.parameters = {
                "type": "object",
                "properties": {
                    "action": {"type": "string", "const": "create"},
                    "title": {
                        "type": "string", "minLength": 1, "maxLength": 1024,
                        "pattern": r"^[^\u0000-\u0008\u000b\u000c\u000e-\u001f]*$",
                        "description": "Task list title (1–1024 characters; no controls except tab, newline and carriage return).",
                    },
                },
                "required": ["action", "title"],
                "additionalProperties": False,
            }
        if type(policy) is ToolSetPolicy and selected_tool.__name__ in ('list_task_lists', 'list_calendars'):
            tool.description += (
                ' Page tokens are opaque and preserved exactly after URL decoding; '
                'the complete discovery form-encoded URL must fit 32768 characters. '
                'Token text forbids controls except tab, newline and carriage return.')
            tool.parameters['description'] = tool.description
        if selected_tool.__name__ == 'manage_calendar':
            tool.description = (
                'Create a secondary calendar; sharing actions are unavailable. '
                'The complete discovery-encoded JSON body (summary, description, '
                f'timeZone) must be at most {CALENDAR_CREATE_BODY_LIMIT} bytes, including keys and spaces. '
                'Encoding uses ASCII JSON escapes (non-ASCII BMP characters use '
                '6 bytes, supplementary characters 12); field character limits '
                'alone do not guarantee this aggregate limit. Timezone must be '
                'a valid installed IANA ZoneInfo key.')
            tool.parameters = {
                'type': 'object', 'additionalProperties': False,
                'description': tool.description,
                'properties': {
                    'action': {'type':'string', 'const':'create'},
                    'summary': {'type':'string', 'minLength':1, 'maxLength':1024,
                                'pattern': r'^[^\u0000-\u0008\u000b\u000c\u000e-\u001f]*$'},
                    'description': {'type':'string', 'minLength':1, 'maxLength':8192,
                                    'pattern': r'^[^\u0000-\u0008\u000b\u000c\u000e-\u001f]*$'},
                    'timezone': {'type':'string', 'minLength':1, 'maxLength':128,
                                 'description':'Valid installed IANA ZoneInfo key; checked before execution.'},
                }, 'required':['action','summary'],
            }
        name = selected_tool.__module__ + '.' + selected_tool.__name__
        if name == task_item.TOOL:
            tool.parameters = task_item.schema()
            tool.description = ('Create one task item in an explicitly named task list. '
                                'Only action=create, task_list_id, and a plain title are accepted. '
                                'If creation cannot be confirmed, check the list before retrying.')
        if name == tasks_page.TOOL:
            tool.parameters = tasks_page.schema()
            tool.description = ("List one page of tasks for a task list. Requires task_list_id and "
                                "max_results (integer 1–20). A returned token is text only; "
                                "continuation arguments are not accepted.")
        if name == events.TOOL:
            tool.parameters = events.schema()
            tool.description = ('List one page of basic Calendar events. Requires calendar_id, '
                'max_results (integer 1–50, not a float, boolean or string), and time_min '
                'and time_max as valid UTC dates and times in YYYY-MM-DDTHH:MM:SSZ '
                '(seconds and literal Z required; no offsets or fractional seconds). '
                'time_max must be strictly later than time_min, by at most 31 days. '
                'For continuation, pass page_token explicitly with the same calendar, '
                'bounds and size. No links are followed.')
        if name == GET_TASK:
            tool.parameters = get_task_schema()
        from .upstream_strict import _SINGLE
        if name in _SINGLE:
            from .policy_single_operation import public_schema
            tool.parameters = public_schema(name)
            if name == 'gdocs.docs_tools.find_and_replace_doc':
                tool.description = (
                    'Replace all occurrences of literal find_text in one Google Doc. '
                    'Requires explicit write_mode EDIT; suggestions and tab_id are unavailable. '
                    'match_case defaults to false. find_text must be nonempty; replacement may be empty. '
                    'Each text is limited to 32768 UTF-8 bytes, with strict Unicode and control checks. '
                    'The complete JSON request must fit 262144 bytes; only one replaceAllText action is allowed.')
        from . import policy_drive_metadata as drive
        if name == drive.TOOL:
            import copy
            tool.parameters = copy.deepcopy(drive.SCHEMA)
            tool.description = ('Rename or change description of the supplied Drive file or shortcut. '
                'Metadata only; at least one non-null name or description is required. '
                'Empty strings are preserved. Performs GET then PATCH without following shortcuts.')
        from . import policy_sheets_add as sheets
        if name == sheets.TOOL:
            tool.parameters = sheets.public_schema()
            tool.description = ('Add one new sheet with an explicit title to the supplied '
                'spreadsheet. Copying, duplication and insertion at a chosen index are unavailable.')
        from . import policy_sheets_read as sheet_read
        if name == sheet_read.TOOL:
            tool.parameters = sheet_read.public_schema()
            tool.description = ('Read formatted cell values from one explicit bounded sheet rectangle. '
                                'May fetch masked error diagnostics; no metadata or formula options.')
        from . import policy_gmail_draft as draft
        if name == draft.TOOL:
            tool.parameters = draft.public_schema()
            tool.description = ('Save one fresh plaintext Gmail draft for the admitted account. '
                'No recipients, attachments, aliases or threads. Explicit include_signature=false is required. '
                'Does not send. An unconfirmed write may have created a draft; do not retry automatically.')
        server.add_tool(tool)
    app = server.http_app(path="/mcp", stateless_http=True)

    async def scoped_app(scope, receive, send):
        token = _policy.set(policy)
        try:
            await app(scope, receive, send)
        finally:
            _policy.reset(token)

    return scoped_app


def run_private_workspace(policy):
    """Use the inherited fd launcher; required scopes come only from bootstrap."""
    policy = validate_policy(policy)
    from .private_launcher import run_private
    run_private(lambda: create_private_workspace_app(policy),
                required_scopes=policy.scopes)
