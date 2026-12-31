# Desktop settings

Open Settings from the sidebar or press **Cmd+,** on macOS or **Ctrl+,** elsewhere. **Escape** or **Back to chat** returns to the workspace. Settings is unavailable in the read-only reply viewer. Some agents accept changes to only some settings; General, Runtime and Local models show the other settings as read-only. These pages are live: agent settings can change the connected agent. Use a disposable target for beta checks and verify the reported result before retrying an unconfirmed change.

## Window zoom

Press **Cmd+plus** (or **Cmd+=**) to enlarge the whole main window, **Cmd+minus** to reduce it, and **Cmd+0** to return to 100%. Use **Ctrl** instead of **Cmd** outside macOS; keypad plus and minus also work. Each step is 10%, from 50% to 200%. Zoom applies to chat, the sidebar, Settings and Help. It does not change the composer font-size preference or the preview’s own **Fit**, **100%** and zoom setting, and it resets to 100% when the window is reopened. When zoom leaves little room, side panes collapse as they do in a narrow window, and the wordmark and sidebar recap can be hidden.

## Current pages

| Page | What to use it for |
| --- | --- |
| General | Open **Processing setup…** to discover resources, review and explicitly apply a plan. From chat, submit `/setup` without arguments or attachments to open the same wizard. Both entry points fall back to **Routing** if the session does not support the wizard. On supported macOS builds, opt in to background approval alerts. |
| Cloud accounts | Manage profiles and connect providers. Rename an account, or choose its Premium, Standard and Light models. **Recommended** follows the provider recommendation. Renaming changes only the displayed name: the profile ID, credential, routes and saved chats stay the same. Canceling the setup wizard does not undo accounts already connected. |
| Routing | Review task tiers and quality, backup accounts and redirects, then **Save routing**. **Project organizer** is its own task row, next to **Compaction & recap**. It defaults to Secondary / Light and is the route for project suggestions. On first initialization the agent copies any saved Compaction override into it once, unless you already chose an organizer route. Later edits, **Reset task defaults** or restarts never relink the two rows. Global redirects apply to it as usual. The foreground chat's model choice does not affect it, and there is no separate organizer model picker. Depending on the route, chat titles, folder names and (only if requested) saved recaps can go to a cloud provider. Transcripts, files, full paths and credentials are never sent. |
| Runtime | Review or change the agent runtime where allowed. Pinned sessions can change the Ollama address and mistral.rs settings, but not the runtime selection or llama-server settings. Saving does not restart the agent; restart separately for changes to take effect. |
| Local models | Review inventory and catalog, and manage models and tiers where supported by the agent. Refresh before retrying if a change was not confirmed. |
| MCP | Review and configure tool servers. Each server shows its transport and an enable switch when the agent reports them. Disabling stops the server for all clients and keeps its saved settings; enabling runs its saved command. Both ask for confirmation. Confirm only trusted commands: saved commands and arguments are plain text, and the agent can start them now and on future launches. Do not enter secrets. |
| Appearance | Save theme, composer font size and send shortcut preferences (Enter, Cmd/Ctrl+Enter, or Button only). |
| Token metrics | Review token usage available from the connected agent. |
| Context | Review the available context composition and estimates. Use `/c` without arguments to open this page from chat. |

For onboarding and troubleshooting, see the [internal beta guide](README.md).

## Historical prototype gallery

These screenshots use example data and show the study, not the live pages. The prototype made no agent calls.

### General

![General](settings/general.png)

[Daylight](settings/general-daylight.png)

### Cloud accounts

![Cloud accounts](settings/cloud-accounts.png)

[Daylight](settings/cloud-accounts-daylight.png)

### Routing

![Routing](settings/routing.png)

[Daylight](settings/routing-daylight.png)

### Runtime

![Runtime](settings/runtime.png)

[Daylight](settings/runtime-daylight.png)

### Local models

![Local models](settings/local-models.png)

[Daylight](settings/local-models-daylight.png)

### MCP

![MCP](settings/mcp.png)

[Daylight](settings/mcp-daylight.png)

### Appearance

![Appearance](settings/appearance.png)

[Daylight](settings/appearance-daylight.png)

### Token metrics

![Token metrics](settings/token-metrics.png)

[Daylight](settings/token-metrics-daylight.png)

### Context

![Context](settings/context.png)

[Daylight](settings/context-daylight.png)
