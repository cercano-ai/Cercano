# Client/Server Architecture

## What it is

An independent agent server owns execution, providers, permissions, and
conversation persistence. The terminal UI and Avalonia desktop client connect
over gRPC, and headless commands use the same agent infrastructure. See the
[local macOS desktop build and launcher](../../features/desktop/launch.md).
Multiple conversations have their own execution state, including working
directory and turn state, instead of sharing one mutable chat session.

## Why it matters

Keep separate projects and investigations in separate sessions while using one
agent service. The terminal interface can evolve independently of the agent,
and the same execution capabilities can serve automation and other clients
without duplicating the agent itself.

## Try it

Launch `cercano-cli` in two terminals and start separate conversations for different
tasks. The client auto-launches the agent server when needed. For a headless task:

```bash
cercano run "Explain the repository structure without editing files"
```

You can also start the server explicitly with `cercano agent`.

## Controls and limitations

- Session-state isolation is **not filesystem sandboxing**. Sessions with tool
  access can affect the same files; use separate worktrees for conflicting edits.
- Permissions remain important regardless of which client submits a task.
- An independent process does not promise that every in-flight task survives a
  client disconnect or server restart. Independent delegated tasks survive a
  launching-turn cancellation while their host remains running, but not host
  shutdown. Auto-launched agents can shut down after the last client disconnects
  when `agent.shutdown_on_last_client` is enabled; explicitly started servers
  are not marked for that auto-launch lifecycle. Persisted conversations are a
  separate feature.
- Server and CLI are separate Go modules; interface changes may require updating both.

See the [architecture reference](../agent-isolation/architecture.md),
[developer build guide](../self-dev.md), and
[session retention](automatic-session-retention.md).

Back to the [feature index](README.md).
