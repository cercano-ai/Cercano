# Cercano Desktop · workspace study 02 (historical)

> Design archive, not beta instructions. The launch commands, sample controls, Avalonia version, keyboard defaults and proposed work below describe the study checkout. In the live client, Send uses the agent, Enter sends by default, appearance preferences can be saved, and tasks and previews are not fixtures. See the [internal beta guide](README.md) for current behavior and [launch](launch.md) for current commands.

![Avalonia workspace in cr4k3r_j4x](workspace.png)

![Avalonia workspace in Daylight](daylight.png)

Switch between cr4k3r_j4x and Daylight in Settings → Appearance → Theme. The selection lasts for this session. Launch directly with `dotnet run --project source/clients/desktop -- --daylight`. Append `--daylight` to the headless render command to capture the light variant. The CLI palette supplies the main colors. Desktop-specific shades distinguish the sidebar, selected chats and preview canvas.

The unit of navigation is a conversation. The project list changes conversations, the tab strip changes whose work you see, and the preview follows an explicit selection. This lets you compare what a worker says against the same screenshot while writing a reply to Main.

## Try it

From the Cercano repository root, run `dotnet run --project source/clients/desktop` with .NET 10. This study uses cached Avalonia 11.3.14. Test migration to 12.2.2 before building out the production controls. Pass `-- --render /tmp/workspace.png` to render headlessly and run navigation checks.

1. Search chat titles or project names. Pin a chat to move it above the project groups, or unpin it to return it to its project. New chat uses the active project. Each project has its own + button. Open [Settings](settings.md) to explore the nine configuration pages.
2. Toggle the left sidebar icon to hide or dock navigation. The adjacent arrow floats navigation over the conversation until you choose a chat. The bottom bar starts at the center column.
3. Select palette.go and hero-tui.png in the right pane. The top-right pane icon hides and restores all tabs. Each tab has a separate external viewer action and a close action. External viewers receive temporary PNG or plain-text snapshots that the prototype cleans up on exit. Changes to those snapshots do not update the workspace.
4. Type a few lines in Main. Enter adds a line. Use + Image or paste a screenshot. Select a thumbnail to inspect it, resize the divider and compare Fit with 100%.
5. Open Image preview and Key bindings. Each has its own transcript. Return to Main and continue the draft. Switch conversations and back to test editor isolation.
6. Cmd+Enter on macOS or Ctrl+Enter elsewhere appends the message locally. Closing the window discards it. No server, model, or project files are touched by Send.

## Recap and transcript messages

The conversation recap stays above the composer while the transcript scrolls. Wrapped lines align with the summary. Hovering a conversation shows its recap, and chats without one reserve no space. The prototype uses sample summaries. The live client should refresh the server-provided recap on turn boundaries.

The sample transcript shows a completed shortcut check, an export retry and a failed export. Each message pairs a colored left border with a heading and selectable detail. The blue info border is a desktop addition. Warnings and errors follow the CLI callout layout. These are illustrative events.

## Interaction decisions

- **Left** — group recent conversations by workspace root. The sample has two projects and session-only pins. Recents sits below Projects and shows up to eight unpinned conversations across projects in last-opened order. Switching agent tabs does not reorder it. Search hides Recents to avoid duplicate results. In the live client, show unread requests next to the conversation even when its project is collapsed.
- **Center** — keep Main first. Child tabs observe execution. Retain completed work, distinguish queued, running, paused, failed and interrupted, and mark liveness unknown on feed loss. Dismiss hides a view. Stop targets a specific task. Never let closing a tab cancel work. Show input requests on Main without stealing focus. Approvals use their own controls.
- **Right** — show the selected image until the user picks another. New output should never replace a zoomed image mid-inspection. Keep thumbnail, full preview and model attachment linked by ID. Missing bytes require a visible reattach action. The sample includes a selectable source file. General file navigation and diffs are future work.
- **Appearance** — use the CLI cr4k3r_j4x palette for deep and surface backgrounds, navy prompts, orange identity, lime focus and cyan activity. Try warm off-white proportional prose for longer reading. Keep code, tools, model routing and context counts monospaced. Compare this against all-amber transcript text in a long session.
- **Narrow windows** — collapse projects first, then preview. Preserve the editor and active tab. In the study both toggles are manual.

## Before live use

Use the existing agent gRPC service for conversation history, task snapshots and subscriptions, authentication and approvals. Verify how an authorized client retrieves image bytes after resume. Keep desktop control behind the shared broker. The sample tabs, tool results, usage and models are fixtures.

Move from the sample attachment strip to ordered text and image segments with atomic selection, deletion and undo. Support drop, validate type and size before decoding, bound decoded memory, and release unused bitmaps. Test native paste, Option/Alt word motion, line selection, dead keys, IME composition, undo and shortcut conflicts on each OS. Check that submitting during composition cannot send an unfinished draft.

## References

[Client/server](../../agent/features/client-server-architecture.md) · [CLI behavior](../cli/README.md) · [Vision input](../../agent/vision-input.md) · [Image input history](../cli/image-input/design.md) · [Task lifecycle](../../../efforts/independent-subagent-lifecycle/spec.md) · [Desktop broker](../../../efforts/cua-computer-use-integration/spec.md) · [Palette](../../../source/clients/cli/internal/theme/palette.go)
