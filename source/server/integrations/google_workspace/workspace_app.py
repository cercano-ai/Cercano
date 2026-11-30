"""Callable trusted resource-server bootstrap; no CLI, loader, or default policy."""
from .upstream_strict import (
    ApprovedToolPolicy, TasksCreatePolicy, _policy, validate_policy,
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
    tool = StrictArgumentsTool.from_function(selected_tool)
    if type(policy) is TasksCreatePolicy:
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
