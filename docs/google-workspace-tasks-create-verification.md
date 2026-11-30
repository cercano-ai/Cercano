# Bounded offline Tasks create adapter

2026-11-29. This checkpoint adds a separate explicit `TasksCreatePolicy` for the
`manage_task_list(action="create", title=...)` branch. It does not register a new
MCP tool or activate a runtime. The original read-only sample remains supported.

The maintained guarded tests execute the pinned upstream function, service
builder and Google discovery request construction. Only network behavior is
synthetic. The observed request is POST
`https://tasks.googleapis.com/tasks/v1/users/@me/lists?alt=json` with a JSON title.
The adapter requires actual Tasks grants and trusted policy before service
construction, hides identity/service arguments, validates the modeled operation
and outgoing request, and consumes one-shot operation/transport/wire budgets.
Write transport bypasses httplib2's automatic connection retry loop; auth refresh
retry and redirects remain disabled. Ambiguous writes are never replayed.

## Review and verification

Initial independent review reproduced dispatch after expiry/invalidation during
connection setup, and acceptance of duplicate JSON keys or UTF-16 bodies. Added
regressions failed before correction. The write path now rechecks bound request
and credential liveness after connect, immediately before dispatch, and requires
bounded duplicate-free UTF-8 JSON without BOMs. This does not claim atomic expiry
checking throughout a network send.

Final independent sequential rereview reported:

- `sh source/server/integrations/google_workspace/upstream_run_offline.sh`:
  115 prepared tests passed; preparation guards 5 normal and 5 optimized passed;
  zero offline-audit blocked events.
- Inert policy/admission unittest suite: 45 passed.
- Both reproduced findings closed without weakening grants or adding retries.

These are direct upstream-tool/discovery tests, not an MCP create flow, real
Google writes, broad seven-app support, native storage or packaged acceptance.
The audit guard is not an operating-system sandbox.

## Trust and maintenance limits

Trusted in-process Python, the builder and pinned dependency integrity remain
assumptions. Decorator module/name checks do not authenticate callable provenance,
and arbitrary monkeypatching of raw requests or HTTP objects is not prevented.
The normal pinned implementation does not expose these capabilities to tool
arguments. The write transport depends on pinned httplib2 internals and needs
reverification on upgrades. At the direct-invocation checkpoint the factory registered only
`list_task_lists`. That limitation is superseded by the explicit-policy factory
checkpoint below.

Detailed evidence: `scratch/google-tasks-create-integration.md` (initial 96-test
result), `scratch/google-tasks-create-review.md`,
`scratch/google-tasks-create-fixes.md`, and
`scratch/google-tasks-create-rereview.md` (superseding 115-test result).

## Explicit-policy MCP factory checkpoint

The factory now selects exactly one inventory from trusted static policy: the
original list-only sample, or `manage_task_list` constrained to create only.
Neither is a default combined policy or production activation. Actual pinned
callables receive raw arguments, avoiding FastMCP default insertion/coercion
before strict preflight. Discovery advertises only required `action: create`
and a bounded nonnullable title, with no unsupported fields.

Independent review first caught a schema advertising unsupported actions and
nullable inputs. Semantic discovery regressions reproduced the mismatch and
verified the correction without relaxing runtime checks. Final independent
sequential rereview passed 139 guarded tests (zero blocked events), 5 normal
and 5 optimized preparation tests, and 45 inert tests. Existing list schema
remains unchanged. Evidence: `scratch/google-tasks-create-mcp-rereview.md`.

This exercises admitted in-process ASGI MCP discovery/calls through actual
upstream and discovery code with synthetic network responses. It does not prove
a real listener/Go permission-loop create flow, real in-flight create MCP
cancellation, live Google, native storage, or packaged acceptance. The custom
FunctionTool adapter depends on the pinned FastMCP behavior.

## Owned-host permission acceptance

A subsequent independently reviewed offline test now exercises actual client
ConnectGoogle/DisconnectGoogle, Lifecycle, coordinated storage, owned private
HTTP, admission, strict factory, pinned upstream/discovery, and agent permission
execution. Only the OAuth issuer, memory credential backend, model provider,
and final resource HTTPS connection/response are synthetic.

Permission denial produces zero resource sends. Approval produces exactly one
Tasks insert POST with the expected title. A simulated BadStatusLine after send
produces an ambiguous error without replay. Disconnect drains the catalog and
artifacts; the previously current handle then fails without another resource
send. Original list acceptance remains intact.

Independent sequential checks passed: combined focused normal tests (17.680s),
combined focused race tests (19.715s, no race diagnostics), and create-only tests
(4.847s). Commands and source citations: scratch/google-tasks-create-host-review.md.
This supersedes the preceding absence of a real listener/Go permission-loop
create test, not the live/native/packaged acceptance limitations. Active-dispatch
cancellation, all ambiguous failure types, manual retry, TLS interoperability,
and durable native storage remain outside this bounded checkpoint.
