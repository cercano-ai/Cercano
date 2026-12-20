# Cercano native desktop client

Requirements approved for planning on 2026-12-20. Track remaining parity checks in feature-parity.md.

## Problem

The approved Avalonia prototype shows the intended workspace, but it uses sample data and local interactions. Users need to work with the same agent, conversations, tools, tasks and settings that they use from the terminal, including when the agent runs on another computer.

## Goals

Preserve the approved three-pane workspace and the nine settings pages from local main at f0b397dd9. Match the running prototype and the default and Daylight screenshots in layout, proportions, type, colors, spacing and icon size. Keep settings page positions and return to the same chat, draft and preview.

The first usable version must connect to a real agent, list history, start or resume a chat, send a message, show streamed text and tool activity, stop an active request on explicit command, then close, reopen and resume without losing or duplicating turns.

Reach terminal client feature parity. Track source locations, protocol support, gaps, implementation and test evidence separately in feature-parity.md. Include independent drafts, scroll positions and previews; native text editing; ordered image attachments and extensible previews; read-only child task tabs; agent-generated recaps; notifications and real approval requests; model and status information; native settings; and built-in and user-defined themes. Enter inserts a newline. Command+Enter on macOS and Control+Enter elsewhere send by default. Make the send shortcut configurable.

## Constraints and non-goals

Use C# and the latest compatible stable Avalonia release. Separate views, view models and testable services. Use compiled bindings, reusable controls, theme resources and dependency injection. Virtualize long transcripts and update only changed content during streaming. Keep fixtures out of production.

Generate typed C# gRPC bindings from the canonical protocol. Reuse agent discovery, lifecycle, authentication, negotiation, reconnection, execution, configuration and storage. Support local and remote agents and simultaneous terminal and desktop clients. Keep protocol extensions backward compatible. Do not run the terminal interface, parse terminal output, duplicate agent logic or create a second conversation or configuration database. Never assume that agent paths exist on the client. When another client starts a turn, the desktop can use `AttachConversation` to watch it. This connection cannot send input or answer permission prompts for that turn. Switching or closing a child task tab must not cancel work. Ending a `SubscribeTasks` stream stops observation only.

Restore user-attached images from the saved conversation after the desktop or agent restarts. The agent stores inline image bytes in the ordered message blocks in SQLite (`turns.content_json`) and returns them in `PersistedTurn.ContentJson`. The temporary image identifiers used by `ExportImage` are not durable. Do not require the original file or a second attachment database. Test with an image between two text segments: remove the source file, restart both processes, resume, and verify order, thumbnail and full preview against the original bytes. Distinguish missing or corrupt data from an expired live identifier.

Settings must distinguish device preferences from agent settings. Apply only the fields the user changed. Show when a change needs an agent restart. Never display a stored API key. Use live token metrics and context usage. Cover the agent's supported runtimes, including `mistralrs`. The prototype's llama-server autostart, context size and GPU offload controls lack matching `UpdateConfig` fields at the audited revision. Track these gaps explicitly; never report a successful change that the agent did not apply or save.

Target macOS, Windows and Linux. Start native validation on macOS. Use automated state, integration, headless and deterministic visual tests. Compare deterministic renders against both approved theme references, not just a successful capture. Cover workspace and settings pages. Support the terminal client's six built-in themes and custom theme editing, saving, cloning, deletion and import. Verify that narrow windows collapse the projects pane first. Include desktop builds and tests in continuous integration and verify packaged launch on each target. Verify editing, input methods, clipboard, window behavior and operating system integration interactively; headless results alone do not establish native support.

## Decisions

### Pins and Recents: defer cross-device sharing

Keep pins and Recents in the desktop sidebar. For this release, keep navigation state separate per device and agent. Recents reflects explicit opens, not the time a conversation was last edited. Conversation history remains on the agent. The user chose to defer synchronization, not to remove either sidebar feature.

| Axis | Per-device navigation now | Shared navigation later |
|---|---|---|
| User experience | Each device has its own pins and opening order | The same user's pins and opening order follow them across devices connected to the same agent |
| Scope | Device preferences keyed by agent and conversation identifiers | Agent storage, protocol support and client updates |
| Risk | Stale references after deletion or an agent switch | Concurrent changes and user isolation |
| Network effects | No extra write when opening a chat | Other devices must learn about opens and pin changes |

## Future work

Synchronize pins and Recents for the same user across devices using the same agent. Include pin and unpin changes and last-opened order. Address existing device lists, concurrent opens, deleted conversations, user isolation and older agents when that work starts. Cross-device synchronization is not a release requirement for this effort.
