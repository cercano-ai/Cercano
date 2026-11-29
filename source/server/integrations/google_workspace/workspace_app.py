"""Callable trusted resource-server bootstrap; no CLI, loader, or default policy."""
from .upstream_strict import _policy, validate_policy


def create_private_workspace_app(policy):
    """Fresh MCP inventory and lifespan, intended only behind private admission.

    No upstream main/configure/global server, OAuth provider or session store.
    Host must explicitly supply an approved policy; supported inventory remains
    pending production approval. HTTP metadata cannot create this capability.
    """
    policy = validate_policy(policy)  # reject before upstream imports
    from fastmcp import FastMCP
    from gtasks.tasks_tools import list_task_lists

    server = FastMCP("Private Workspace", auth=None)
    server.tool(list_task_lists)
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
