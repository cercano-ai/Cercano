# Cercano Desktop internal beta guide

Use a disposable workspace and synthetic prompts, images, and tasks for beta checks. Start with [Launch and attach](launch.md) for prerequisites and the correct launch target. Before sending, check the connection status, conversation, and working folder; the desktop is a live agent client, not a mockup.

## Setup and settings

Open **Settings** or press **Cmd+,** on macOS (**Ctrl+,** elsewhere). **Back to chat** or **Escape** returns to the workspace; chat controls are not available while Settings is open. In **General → Processing setup…**, let discovery finish, review the proposed configuration, and explicitly apply it. A discovery failure is not an empty inventory. Cancel before Apply if unsure; accounts already connected in the wizard stay connected. The wizard records progress, not credentials, in shared `wizard_state.yaml`.

Submit `/setup` without arguments or attachments to open the same wizard as **General → Processing setup…**. Both entry points open **Routing** instead if the session does not support the wizard. Use **Cloud accounts** for sign-in and **Routing** for model selection, fallbacks and redirects. **Runtime** changes need an agent restart; Save does not restart it, and pinned sessions cannot change runtime there. **Local models** shows inventory and available actions. The wizard only offers local helpers when hardware and catalog checks pass, including at least 48 GB system RAM and sufficient usable memory in a single pool. **MCP** can start commands on the connected agent and store arguments in plain text: use only trusted commands, never secrets. See the [settings reference](settings.md) for all pages.

## Ownership and Resume

Selecting saved history does not give you control. If a saved chat is read-only, use **Resume** when offered and wait for ownership before sending. A read-only reply viewer follows terminal replies when the agent supports it; it cannot configure or send. If live viewing ends, what remains visible may be saved history only.

Resume, and Send on a chat you do not control, first try to reconnect to the running host that already has the chat. This stops nothing and works even where Cercano cannot stop the old host itself. If the chat is open in another client, you are asked before taking over. After reconnecting to another running host, or taking over from another client, Send keeps your draft and asks you to send again, because a new message can interrupt a reply still in progress. When this client's own host already has the chat and no other client is attached, one Send resumes and sends. The option to terminate the old host appears only when that host is unreachable or no longer holds the chat.

Read the confirmation carefully: **takeover** removes the previous client's control and disconnects attached viewers, but leaves running work on its current host. **Terminate old host and recover** is different: it can interrupt every conversation and task on that host. Committed history is preserved, but unsaved output can be lost and pending writes or external effects may be uncertain. Neither Resume nor recovery replays interrupted actions. If Resume fails, do not assume the old host was stopped or resend work blindly.

## Sidebar and tasks

- Search chats by title or project, not transcript text. Pins appear first; Recents and Projects can show the same chat. Search can reveal archived matches without changing the normal folds or paging. Hover over a row, or Tab to it, to show its **Pin chat**/**Unpin chat** and **Archive chat**/**Restore chat** buttons. Double-click a chat title to rename it. **Cmd/Ctrl+F** instead searches the loaded transcript of the visible chat or task; **F1** opens Desktop Help.
- **Main** is the parent conversation. Select a task tab to inspect its transcript. When a task completes, its tab closes automatically, even if selected. Tabs explicitly reopened with **Reopen tabs** stay open for inspection until you close them. **×** hides the tab without stopping the task. **Stop…** on a task is a separate confirmed action, available only when the client can request it. Check the parent, task and child IDs in the dialog; requesting stop leaves the tab open. A saved tab or a lost feed is not proof that the task is still running, or that it stopped.

## Composer, queue and attention

By default **Enter** sends and **Shift+Enter** adds a line; change the send shortcut in Appearance. Submitting while a reply streams normally stages the prompt and attachments in that chat's FIFO queue. Slash commands are not staged. With an empty editor, **↑** restores the newest queued prompt and its images for editing. An empty submit with a drainable queue can steer: it stops the active reply so the next queued prompt can start. Composer **Stop** also cancels the current reply and can advance the queue; it is not “clear queue” and does not stop task tabs. Restored queues need explicit submission; after an interruption, use **Check saved messages** when offered before continuing.

When a conversation needs input, the title bar and its sidebar rows pulse, even if you are working in another chat. Each affected row pulses until its pending input clears; the title bar keeps pulsing until no conversations need input. Select a pulsing conversation and review the actual request on Main; allow once or deny an approval there when you control it. The pulse does not grant control. When an autonomous run stops because it needs you, Main shows an **Autonomous run paused** block with the full reason, and the chat keeps pulsing after the reply ends. If the turn that paused the run also asked you one question, that block shows the question first, then the reason, instead of a separate Info callout. Your next message in that chat resumes the run. Optional **General → Approval alerts** on supported macOS builds requires OS permission and displays only “Cercano needs your attention” in the background.

## Formatting and previews

Replies render supported Markdown, including inline formatting, fenced code and tables. Table cells wrap; wide tables scroll horizontally in the row. Expand tool activity inline, or use **Examine in preview** to inspect calls and available raw output without changing the inline expansion. See [Transcript and previews](transcript/README.md).

Paste or choose up to 16 local images (20 MiB each, 32 MiB total; draft undo history can also count against the draft budget). Click an available thumbnail to inspect it in the right pane; use **Fit**, **100%**, zoom, or the separate external-open action. Eligible local images presented by a completed live reply may open automatically. Auto-open does not fetch remote images, force open a pane you hid, or override a tab you chose during that turn. Missing or unsafe image paths may not preview. A preview is not a general file browser or editor.

## Troubleshooting and diagnostics

| Symptom | What to check |
| --- | --- |
| Cannot connect or the wrong chats appear | Compare the status and target with [Launch and attach](launch.md). Do not test against a real conversation to diagnose a target mismatch. |
| Send disabled or queued work stalled | Check Settings is closed, history is loaded, and the selected chat is owned. Review any pending request. Use **Check saved messages** if offered and inspect saved output before explicitly sending anything again. |
| Task tab disappeared or stopped updating | Try **Reopen tabs**. Do not infer execution state from an absent tab or an unverified feed. |
| Setup, settings save or stop is unconfirmed | Reopen or refresh the relevant page or view to check the confirmed state before retrying. A lost response is not proof that nothing happened. |
| No image preview or alert | Check the pane and whether image bytes are available and valid. For alerts, check that the option is available and enabled, macOS permits notifications, and the window is in the background. |

Get the version from **F1 → Desktop Help**. Record OS/build, launch mode, exact steps with fixtures, expected versus actual result, and status text. Interaction diagnostics are bounded (256 KiB) at `Cercano/Diagnostics/desktop-interactions.jsonl` beneath `~/Library/Logs` on macOS or the local application data directory elsewhere. Last-chance reports may appear under `Cercano/CrashReports` at the same root; they are not session recovery. Review and redact any excerpt before sharing; do not include credentials, transcripts, or real attachments.

## Verification and limits

This guide was checked against `source/clients/desktop` (including `SetupWizardFlow`, `WorkspaceViewModel`, `PromptQueue`, `WorkspaceTasks`, `InputAttention`, `ReplyImageAutoOpen`, and `InteractionDiagnostics`) and relevant cases in `source/clients/desktop.tests` and `source/clients/desktop.windowtests`, including `ViewerResumeTests`, `WorkspaceQueueTests`, `SetupApplySafetyTests`, `MarkdownTableWindowTests`, and `ReplyImageAutoOpenWindowTests`. This was a source and test review, not a live smoke test. Agent capabilities, ownership, host access and platform packaging determine which controls are available. The [workspace study](design.md) and galleries are historical, not instructions for the current beta.
