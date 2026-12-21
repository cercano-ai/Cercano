# Desktop feature parity

**Phase 2 update:** Avalonia 12.2.2 comparison in acceptance.md supersedes the original render counts. Desktop now builds client-only bindings from source/proto/agent.proto. Generated AgentGrpc.cs method names match all 108 declarations (96 Agent, 6 Worker, 6 Enterprise); no live calls tested. Native icons use the website artwork; macOS arm64 publish copied PNG and ICNS unchanged before the upgrade. Installed appearance pending.

## Phase 1 snapshot

**Baseline:** 20/20 byte-identical prototype reference renders, recorded in [acceptance.md](acceptance.md): workspace and nine settings pages, each in default and Daylight, Skia headless at 1440 × 860, 1×. No live desktop features. **Local** means implemented against prototype state only; **Demo** means sample data or illustrative controls; **Missing** means no equivalent control or flow was found. Desktop interaction names below are proposed wherever the functionality is not already local. A Go handler is evidence of a server entry point, not a desktop integration or a passing test. The desktop project (`source/clients/desktop/Cercano.Desktop.csproj`) references Avalonia, not generated agent bindings; `Workspace.Send` adds a local `Prompt`.

Source shorthand: **CLI** = `source/clients/cli`; **UI** = `CLI/internal/ui`; **slash** = `CLI/internal/slash`; **Desktop** = `source/clients/desktop`; **S** = `source/server/internal/server`; **P** = `source/proto/agent.proto`; **AC** = `source/server/pkg/agentclient/client.go`. Server handler names in the matrices resolve through the index below. Test references are existing source evidence, not results from this audit.

## Registered CLI commands

Cross-check: `UI/model.go` constructs the registry via `Register*` and switches on `slash.Result*`; `slash/registry.go` dispatches exact names and aliases case-insensitively, suggests prefixes without executing them, and completes sorted canonical names. No terminal emulation or slash parser is required on desktop if the same operations are accessible in native controls. The inventory contains 39 canonical commands plus four aliases, including the loop-generated names in `slash/model.go` and `slash/permissions.go`.

| CLI command(s) | CLI implementation and behavior | Desktop equivalent / baseline | Agent support |
|---|---|---|---|
| `/help` | `basic.go` lists registry names, aliases and help | Header Help or F1 opens the desktop action reference: current Send shortcut, Find, Settings, task close vs. stop, and desktop assembly version. No slash parser. | Client only |
| `/quit`, `/exit` | `basic.go`, `UI/model.go` intentional exit | Native window close — Local; disconnect/release semantics missing | Close client transport; lifecycle release for managed host, not `ShutdownAgent` by default |
| `/clear` | `basic.go`, `UI/model.go` resets active scrollback and selects a fresh conversation; managed dev host acquires before replacement | New chat — Local (`Navigation.NewChat`); preserve old server history | Fresh ID on owning send or managed `LifecycleAcquire`; not `DeleteConversation` |
| `/search [text]` | `basic.go`, `UI/conversation_search.go` searches readable text in active conversation | Find in chat — Missing; sidebar filter searches sample chat titles, not transcript | Client search over loaded/recovered turns; no dedicated transcript search RPC |
| `/history`; `/resume [id]` | `history.go`, `UI/history_view.go`, `UI/model.go`: picker or ID-selected resume | Sidebar and search — Demo; agent paging/filter/resume Missing | `ListConversations`, `GetConversation`, `StreamResumeConversationViewportFirst`; legacy resume shapes available |
| `/rename <title>` | `history.go`, `UI/model.go` rename active conversation | Conversation overflow → Rename — Missing | `RenameConversation` |
| `/config`; `/config show`; `/config <key> <value>` | `config.go`: open settings, read config, or patch. Supports hyphen/underscore forms for local runtime/model, Ollama URL, cloud provider/model/API key/base URL, elide/lossy tool results, raw/compacted retention days, keep forever, compaction enabled, tool elision only; also `models.<runtime>.<tier>` | Settings and read-back/error state — Demo | `GetConfig`, `UpdateConfig`; do not expose raw keys |
| `/s`, `/settings`; `/theme`; `/c`; `/m`; `/runtime` | `settings.go`, `theme.go`, `contextview.go`, `runtime.go`: unified surface opens General, UI, Context, Local Models or Runtime respectively | Matching pages — Demo, except local palette changes | See settings matrix |
| `/cloud [list]`, `/cloud use <profile>`, `/cloud key …` | `config.go` lists profiles, activates a profile, sets a profile key | Cloud accounts list, activation and credential editor — Demo | `GetCloudProfiles`, `SetActiveCloudProfile`, `SetCloudProfileKey` |
| `/setup` | `setup.go`, `UI/wizard_page.go` onboarding/repair, provider and local runtime selection | Guided setup — Missing | Config, cloud, routing, runtime/install and setup reset handlers; not a single wizard RPC |
| `/color <token>` | `color.go`, `UI/model.go` applies prompt border color; palette aliases and hex | Appearance → prompt accent — no live/persisted equivalent | Local theme state, not inference config |
| `/locus [mode]` | `locus.go` reads/updates reasoning locus (`cloud_only`, `cloud_primary`, `open_primary`, `open_only`); help and errors incorrectly advertise `local_primary`/`local_only` | Routing → explicit locus selector — Missing | `GetConfig`, `UpdateConfig` |
| `/model [status]`, `/model models <profile>`, `/model set <profile> <exact-model-id>`, `/model clear`; `/escalate`, `/ultrathink` | `model.go`, `UI/model.go`, `UI/session_tier_picker.go`: inspect/discover/override/clear main-chat route; shortcuts select Premium | Model/status picker — Demo footer and tier slots, no session override | `SessionModel`; `ListCloudProfileModels` for discovery; do not replace saved routing to implement session override |
| `/strict`, `/permissive`, `/bypass`, `/mode <mode>` | `permissions.go`, `UI/model.go`: active permission mode | General permissions and session permission selector — Demo | `GetPermissionMode`, `SetPermissionMode`; decisions are separate scoped RPCs |
| `/plan [off\|profile]` | `plan.go`, `UI/model.go` applies read-only planning / session profile; `off`, `default`, `none`, `exit` leave planning | Composer mode / plan badge — Missing | `GetSessionProfile`, `SetSessionProfile` |
| `/auto <prompt>` | `auto.go`, `UI/model.go`: submits autonomous-run request with approval of run brief | Composer action and explicit brief approval — Missing | `StreamProcessRequest` and normal scoped approval/event flow; no separate start RPC |
| `/context` | `context.go` reads project `.cercano/context.md` via CLI filesystem | Local viewer via explicit selection of context.md (UTF-8, 1 MiB); distinct from Context settings page | Local read only when path is local; no equivalent arbitrary remote-file RPC identified |
| `/context-regen`, `/compact`, `/clear-compacted-context`, `/elide-context` | `context.go`, `UI/model.go`, AC: rebuild from raw turns, incremental digest, clear derived compaction without regenerating, or stub existing tool results in current in-memory send-view | Context actions with progress and scope/confirmation — Missing | `RegenerateContext` (three modes), `ElideContext`; raw history is not deleted by those actions |
| `/export trajectory [path]`, `/traj [path]` | `export.go`, `UI/model.go` opens trajectory export view | Export dialog — Missing; Preview external-open exports only local samples | `ExportTrajectory`; save returned data on client, not at a presumed local server path |
| `/tools`, `/tool <name> [args JSON]` | `tools.go`, `UI/model.go` list and direct invocation, rendering text/rows/JSON | Capability browser and explicit invocation — Missing | `ListTools`, `InvokeTool`; `InvokeCapability` is separately exposed; retain scope and policy checks. CLI help distinguishes direct unary invocation (no confirmation stream) from normal model-driven approval |
| `/mcp [list]`, `/mcp add`, `/mcp remove`, `/mcp restart` | `mcp.go`: bare opens dashboard; `list`, `add <name> <cmd> [args…]`, `remove <name>` and `restart <name>` operate on hosted MCP servers | MCP page — Demo | `ListMcpServers`, `AddMcpServer`, `RemoveMcpServer`, `RestartMcpServer` |
| `/d [repo-path]`, `/dev` | `dev.go` resolves repo (explicit, cwd, `CERCANO_REPO`); `UI/model.go` switches development context/presentation | Explicit development-host diagnostics/actions — Missing | Dev-host identity/lifecycle where selected; repo discovery is client-local, not a remote filesystem operation |
| `/restart-agent`, `/bounce` | `restart_agent.go`, `UI/model.go` restart flow, not ordinary exit | Restart agent with warning and connection-state recovery — Missing | `ShutdownAgent` plus authorized local relaunch or appropriate managed host lifecycle; not generic remote relaunch |
| `/version` | `version.go`, `UI/model.go` shows TUI and connected development host identity | About / Connection diagnostics — Missing | Client build version plus `GetDevelopmentHostIdentity` on applicable host |

**Entry points (`CLI/main.go`, AC):** `--address` uses `DialExisting` (connect only); default uses discovery/auto-launch, `--resume`/`-r` opens picker, `--session` targets an exact saved session, `--setup`/`-s` opens setup, `--version` reports client version, `--mdtest` is a rendering diagnostic. `--installed-state`, `--installed-runtime-root`, `--dev-host`, `--dev-host-action`, `--dev-host-destination`, `--dev-host-handover`, `--dev-host-receipt` select installed/development lifecycle contexts, not project tabs. Desktop needs connection selection/history/setup/About and appropriate developer entry points; `Desktop/Program.cs` only offers study launch/render options (`--daylight`, `--render`, `--render-settings`). CLI markdown diagnostic maps to test tooling, not a required menu command.

## Menus, focus and shortcuts

CLI uses context-sensitive panes, strips and overlays, not native menus. Desktop has sidebar, header and settings/preview controls; the mapping below preserves reachable actions and modal priority rather than prescribing literal TUI keystrokes globally.

| Surface / source | Terminal controls | Desktop mapping / baseline |
|---|---|---|
| Prompt (`UI/model.go`, `prompt_input.go`, `prompt_image.go`) | Enter submit; Shift/Alt+Enter newline; Ctrl+V image capture; prompt editing/history via arrows, selection/copy, select all, undo/redo and word/line movement; Tab accepts suggestion on empty input or completes slash command | Enter newline, Cmd+Enter macOS / Ctrl+Enter elsewhere sends; platform modifier+V checks clipboard bitmap; attachment picker/chips — Local (`Program.OnEditorKey`, `Pick`, `Send`). Live suggestions, queue, configurable submit, ordered text/image draft, drop and native editing/IME validation remain open |
| Chat (`UI/model.go`, `keys.go`, `conversation_search.go`) | Ctrl+F transcript find; Esc cancels own active turn, preserves queued follow-up; Ctrl+C context-sensitive cancel/exit; PgUp/PgDn and Ctrl+U/D/B/F scroll when routed to transcript; focused tool entries Up/Down, Enter/Tab fold, Esc back | Find, Stop, keyboard-accessible tool disclosure, copy, scroll and jump-to-latest — live Missing; sample transcript only. Find must take precedence in its context over generic scroll |
| Chat/child strip and task pane (`UI/chat_tabs.go`, `task_pane.go`) | Shift+Tab from prompt focuses strip; Tab/Right, Shift+Tab/Left, 1–9 switch; X dismisses child; Enter/Esc returns focus; Ctrl+T toggles task pane; pane PgUp/PgDn, Home/End, Left/Right | Distinguish chat navigation from child tabs and task status area — sidebar Local, child strip/pane Missing. Closing child UI must not stop work |
| History picker (`UI/history_view.go`) | `/` edits filter; Up/K, Down/J move, Enter opens; Right/L, Left/H change page, PgUp/Ctrl+B and PgDn/Ctrl+F page; Shift+Tab view navigation; Esc/Q closes. Filter Enter/Tab applies, arrows leave field, Esc exits filter, Backspace edits, Ctrl+C/U clears | Sidebar search, explicit history open and keyboard navigation; sample title/group list only (`Navigation.cs`); agent paging, filters and open-by-ID Missing |
| Config surface (`UI/config_tabs.go`, `config_surface.go`, `settings_page.go`) | Left/Shift+Tab, Right/Tab and 1–9 select tabs; Enter/Down enters page; body focus and Esc route through overlay/unsaved guard before close; save/discard confirmation Y/N/Esc | Sidebar Settings, Cmd+, / Ctrl+,, Back to chat, Esc, page menu — Local (`Settings.SettingsShortcut`, `GoToPage`); guard/apply/read-back not live |
| Runtime, model and setup (`UI/keys.go`, `runtime_dashboard.go`, `wizard_page.go`) | Command-modifier+M opens model dashboard from chat; F1 opens unresolved installation chip; runtime Tab/Shift+Tab and page scroll, pickers arrows/Home/End/Enter/Esc plus Ctrl+R refresh where offered; wizard Up/K, Down/J, Enter, Esc/Q | Runtime and Local models pages plus setup/status actions — Demo; wizard and install/refresh/progress controls Missing |
| MCP (`UI/mcp_dashboard.go`) | Up/K, Down/J select; A add; D/Enter detail; R restart; X remove | Page/list/row actions — Demo (`WorkspaceSettings.McpPage`); no hosted process changes |
| Context (`UI/context_view.go`, `UI/model.go`) | Standalone view: R refresh, Up/K, Down/J, full/half-page scroll, Esc/Q back. Integrated prompt view: Ctrl+R refresh, Ctrl+O sent vs original, Ctrl+E export, Left/Right fold or expand when draft is empty | Context page with refresh, copy/export and separate edit/maintenance actions — Demo; no real context |
| Approvals, input, login, rollover (`UI/model.go`, `authentication.go`) | Active prompt/modal owns keys; Enter confirms/submits where shown, Esc/Ctrl+C dismiss or cancel according to prompt; failed auth can be acknowledged via Enter | Inline owner-only buttons, accessible dialogs and return focus — Missing; do not bind generic Enter to approval while editing |
| Desktop-native workspace (`Navigation.cs`, `Preview.cs`, `Transcript.cs`) | CLI uses history/chat tools, not the same three-pane shell | Local dock/hide/popout, resize, fold groups, search, new chat, pin, explicit-open recents, preview toggle, per-chat tabs, close/zoom/external-open and seeded recap. Native application menu, actual task/action routing, durable preferences and cross-platform accessibility unverified |

## End-to-end flow matrix

| Flow | CLI / agent source and contract | Desktop baseline → remaining parity |
|---|---|---|
| Local start; explicit local/remote attach; identity and negotiation | `CLI/main.go`, AC `Dial`, `DialExisting`, connection intent/version/credential-policy logic. Explicit attach may redial selected endpoint but never launch local agent; base transport is not itself a secure remote tunnel | Missing → typed client, trusted endpoint/auth policy, negotiated feature availability, meaningful unavailable/incompatible state; reconnect without silently switching agents. Close/release/shutdown are distinct |
| Project/history/new/open/rename/delete | `UI/history_view.go`, `model.go`; conversation metadata/working directory and `List/Get/Rename/DeleteConversation`; `StreamResumeConversationViewportFirst` tail, server hydration, older pages; legacy `StreamResumeConversation`/`ResumeConversation` fallback | Demo → real metadata grouped by project, local state keyed by agent/chat, cleanup of deleted references, confirmed deletion, stable viewport on prepend, no accidental re-send or double history |
| Compose/send/continue/stop | `UI/model.go` stages normal mid-stream entry; slash commands bypass queue; empty Enter promotes staged input with special handling for a blocked `task_wait`; `S/server.go` `StreamProcessRequest` owns one running generation, maps inbound images and streams text, status, tools, errors and completion. Stop cancels owner stream. `SuggestNextPrompt` is independent of sending | Local append → long-lived owner call outside selected view, incremental rendering, tool disclosure via `GetToolCall`, explicit Stop, draft/queued-input retention, reconnect/reconcile after uncertain write rather than blind retry |
| Observe another client, resume after loss | `AttachConversation` uses `ReplayPage` and epoch/generation/sequence; `S/generation_attachment.go`, `S/events.go`, `UI/conversation_attachment.go`. Reconcile persisted identities on replay gaps/completion. Cancellation of observation does not cancel owner. `SubscribeEvents` is not the main transcript | Missing → independent observer, stale/duplicate fencing, revoke/disconnect indicator, no send or decision controls for the observed turn; never replay the user's prompt as recovery |
| Tool approvals, questions, auth and rollover | `S/server.go` `AllowToolCall`, `DenyToolCall`, `AcceptRollover`, `DeclineRollover`; streamed scoped requests/snapshots, including `input_requests` and `authentication_required`; `S/authentication_gate.go`, `cloud_reauthentication.go`; CLI confirmation model binds prompt origin | Missing → current owner request only, clear stale/resolved requests, explicit denial/cancel, authorized auth restart, redact notification contents, notification focus does not grant authority. No generic public `AnswerInput` RPC in `Agent`; follow existing scoped decision path |
| Recap, tools, counters and status | Conversation `recap`/`recap_updated_at`; tool details on demand; `GetContextUsage`, `GetCompactionState`, `GetTokenMetrics`, runtime status and `SessionModel`; `UI/model.go` tracks progress and turn usage | Demo recap and literal footer → actual connection, lifecycle, model, task, token/context status; never equate context size with consumed-token totals |
| Draft and preview across chat switches | `UI/prompt_input.go`, `prompt_image.go`; `Desktop/Program.cs`, `Navigation.cs`, `Preview.cs` keep local state per chat, preview tabs, zoom and temporary external export | Local subset → persist intended local preferences, preserve draft including selection/scroll/focus, handle disappearing files, safe local copies of authorized payloads; do not shell-open server paths |
| Context maintenance, raw history and export | `S/context_regen.go`, `context_turns.go`, `context_edit.go`, `trajectory_export.go`: export context/trajectory, raw turn retrieval and explicit propose/delete APIs are distinct from compaction/elision | Demo context → real read-only viewer, deliberate maintenance and destructive actions kept separate, progress, failure and read-back; Preview external-open is not trajectory export |
| Managed/developer lifecycle and policy | CLI dev host flags and `S/coexistence_identity.go`, `lifecycle_controls.go`, `resume.go`, `dead_owner.go`, `forced_cutover.go`, `terminal_close_observation.go`; skills/capabilities and enterprise controls are agent/host concerns | Missing → keep managed lifecycle and machine controls behind existing broker/transport and policy; don't infer authority from connection or implement worker execution in C#. Expose deliberate desktop operations only when supported |

### Independent tasks

| Flow | Verified source / contract | Desktop baseline → remaining parity |
|---|---|---|
| Launch and route | [Independent tasks](../../docs/agent/independent-tasks.md); `source/server/internal/capabilities/builtins/dispatch_cap.go`, `builtins.go`, `S/taskbridge.go`, `source/server/internal/taskrun/manager.go`: `dispatch`/`workflow` return acceptance (`task_id`, `child_id`), not final text. Class chooses saved route; optional light/standard/deep overrides quality, not the chosen destination. Host binds cwd, grants, budget and identity | Missing → show accepted/running/terminal independently of main turn; no separate desktop scheduler or public `Dispatch` RPC |
| Observe, inspect, wait, stop | `task_control.go` in builtins registers `task_list`, `task_inspect`, `task_wait`, `task_stop`: host-bound per-chat tools. Inspection provides retained evidence, wait cancellation is not stop, explicit stop targets selected task. `S/task_subscription.go` `SubscribeTasks`: scoped snapshots and persisted progress, paged reads/backpressure, cursor dedup and reconnect, not token-by-token | Missing → select chat/child and resume its feed using the correct cursor, suppress stale events on switch; explicit stop separate from close or disconnect; display progress as recorded evidence, not verified child claims |
| Child presentation and completion | `UI/chat_tabs.go`, `task_pane.go`, `S/task_completion.go`, `task_subscription.go`; `ListSubAgents`, `DismissSubAgent`, `ReopenSubAgent`. Closing dismisses; restart interrupts unfinished execution; no automatic tool replay. Completion can trigger a main-chat follow-up via normal attachment at a safe boundary. Main presentation suppresses routine successful polling/control noise, not failures, explicit stops or actionable approvals | Missing → child tabs, status/result/transcript, durable completion once, dismiss/reopen while running, reconnect and interruption badge. Preserve child evidence and keep routine poll records out of ordinary chat |

### Vision and attachments

| Flow | Verified source / contract | Desktop baseline → remaining parity |
|---|---|---|
| Capture, compose and send | `UI/prompt_image.go`, `UI/model.go` `promptImagesToInline`; P request `images` and `S/server.go` request mapping; `source/server/internal/runner/core.go` persists user blocks; `source/server/internal/agent/user_blocks.go` interleaves `[image N]` markers | Local picker, clipboard, chip removal, thumbnail and zoom (`Program.cs`, `Preview.cs`); no bytes leave desktop. Send ordered text/image blocks, handle image limits/decode failures, and keep plain text usable |
| Inspect on agent | [Current vision audit](../../docs/agent/vision-input.md), `source/server/internal/toolstack/vision.go`, `internal/visioninspect/{visioninspect,locus,cache}.go` and `internal/capabilities/builtins/inspect_image.go` relative to server: `inspect_image(image_id, question)` is an agent-only leaf, not external MCP. Cloud-only never calls local, open-only never calls cloud; either mixed mode prefers confirmed cloud vision then configured local fallback. Transport support alone is insufficient. Successful answers cache by conversation/image/normalized question, not route; unavailable/missing/provider failure is tool text, not guaranteed inference | Missing → wire routing status and attachment delivery; respect model/route availability and reattachment prompts. Do not promise a route change invalidates cached answers or use live inference as baseline evidence |
| Persisted image, live export and restart | P `PersistedTurn.ContentJson`; `source/server/internal/hostsvc/persistence/persistence.go` maps saved blocks; `S/server.go` `ExportImage` reads the scoped temporary attachment store (missing/ambiguous IDs fail). Temporary images and inspection answers are not restart storage; child inheritance does not change that | Demo preview → recover persisted ordered blocks, verify text/image/text and exact bytes after deleting source and restarting client+agent; distinguish historical preview from a live inspectable attachment; impose byte/pixel bounds. Desktop must not depend on `ExportImage` IDs for history |

## Settings parity

`UI/config_tabs.go` exposes General, Cloud, Routing, Runtime, Local Models, MCP, UI, Token Metrics, Context. `Desktop/Settings.cs` opens corresponding nine pages and retains page state/scroll while the window lives; `InferenceSettings.cs` and `WorkspaceSettings.cs` provide sample controls. Agent-backed edits need sparse patches, validation, concurrent unrelated-edit preservation, error display, read-back and restart indication. Do not replace agent config with a desktop settings store.

| Desktop page / implementation | CLI controls and authority | Baseline / gaps |
|---|---|---|
| General (`GeneralPage`) | `settings_build.go`, `settings_page.go`: permissions strict/permissive/bypass; read-only port; shutdown on last client; Development Tools watchdog enabled/echo/mode/checks/escalation, tool loop limit, compaction/elision and retention settings via permission/config APIs | Demo → wire real toggles and validation; keep local window close distinct from last-client exit, expose missing development settings without claiming defaults applied |
| Cloud accounts (`AccountsPage`) | Cloud profile provider/catalog/editor and wizard: active/backup profiles, endpoint/model tiers and discovery, key/token inputs, Claude login/code and ChatGPT login; reauthentication follows scoped gate. `GetCloudProviders`, `GetCloudProfiles`, `Upsert/RemoveCloudProfile`, `SetActiveCloudProfile`, `SetBackupCloudProfile`, `SetCloudProfileKey`, `ListCloudProfileModels`, login/auth handlers | Demo → no secret storage/display in desktop logs or samples; masked/read-back state and provider errors, unknown vision capability cannot be treated as supported |
| Routing (`RoutingPage`) | CLI config Routing, `UI/config_tabs.go`, `S/routing_settings.go` `UpdateRoutingAssignments`; locus via `UpdateConfig`, per-session choice via `SessionModel`; task class/destination/quality and fallbacks are separate from session overrides | Demo assignments/backups → live destinations, cycle/invalid route rejection and save read-back; no silent reroute on unsupported fields |
| Runtime (`RuntimePage`) | `UI/runtime_open_model.go`, `runtime_dashboard.go`: Ollama URL, runtime selection including mistralrs, managed default model, install/readiness, start/stop/restart/logs. `UpdateConfig` has mistralrs ISQ, paged attention and relative/absolute KV memory, effective on restart | Demo Ollama/llama-server only → add mistralrs and supported controls. P `UpdateConfigRequest` has no explicit fields for illustrated llama-server auto-start, context-window size or GPU-layer offload; `open_default_model`, runtime start and shutdown-on-last-client are not substitutes |
| Local models (`ModelsPage`) | `UI/runtime_dashboard.go`, `runtime_open_model.go`: inventory, online catalog/refresh, RAM estimates, download/cancel/delete, serving state and slot assignment. `ListRuntimeModels`, `RefreshOnlineCatalog`, `GetModelRAMEstimate`, model lifecycle RPCs; `UpdateConfig` per supported tier | Demo → real inventory, progress and model assignments. P’s `model_tier_key` comment is stale: `S/server.go` delegates to `source/server/pkg/config/models.go` `ApplyModelTierPatch`, which accepts `<runtime>.<tier>` including `vision` (and `-` clears). Read back the effective runtime slot, not just the requested override |
| MCP (`McpPage`) | `UI/mcp_dashboard.go` list/status, add, detail, restart, remove, with hosted config and transport handling in S | Demo → use agent-hosted endpoints/processes; confirm changes, report failed launch and guard credential values |
| Appearance (`AppearancePage`) | `CLI/internal/theme/{builtins,registry,serialize}.go` and CLI UI theme settings: `cr4k3r_j4x`, `phosphor`, `synthwave`, `daylight`, `meadow`, `dawnwave`, accent plus custom editing/save/clone/import/delete | Local default/Daylight, other controls illustrative → all six and native custom theme round trip; local preferences, no agent settings RPC |
| Token metrics (`MetricsPage`) | S `GetTokenMetrics`; CLI Token Metrics report queries consumed tokens, not calculated from current context | Demo → authoritative report/loading/error/empty states, selected interval and data granularity |
| Context (`ContextPage`) | `UI/context_view.go` and `UI/model.go` refresh and display active context with tool/message breakdown; context usage, compaction state and export/turn retrieval handlers; explicit edit/maintenance separate | Demo → active conversation read-only report, correct source, refresh/errors, scoped maintenance/export from separate actions |

## Protocol handler inventory and boundaries

All 96 `Agent` RPC declarations in P were matched by name to `*Server` methods in S (no unmatched declarations). This index records handler location, not that all endpoints are appropriate for UI exposure. Every row remains **unwired on desktop**.

| Domain | RPC → handler file in S |
|---|---|
| Connection and lifecycle | `ShutdownAgent` → `server.go`; `GetDevelopmentHostIdentity`, `CheckRetainedSession` → `coexistence_identity.go`; `GetCredentialPolicy` → `credential_policy.go`; `LifecycleAcquire`, `LifecyclePrepare`, `LifecycleValidateReceipt`, `LifecycleClaim`, `LifecycleRelease`, `LifecycleRelinquish`, `LifecycleList`, `LifecycleRetire` → `lifecycle_controls.go`; `LifecycleResume` → `resume.go`; `LifecycleRecover` → `dead_owner.go`; `LifecycleForceRelinquish` → `forced_cutover.go`; `ObserveTerminalClose` → `terminal_close_observation.go`; `CancelClosingTasks` → `cancel_closing_tasks.go` |
| Conversations and turns | `ListConversations`, `GetConversation`, `ResumeConversation`, `StreamResumeConversation`, `StreamResumeConversationViewportFirst`, `DeleteConversation`, `RenameConversation`, `ProcessRequest`, `StreamProcessRequest`, `AttachConversation`, `SuggestNextPrompt` → `server.go`; `SubscribeEvents` → `events.go` |
| Task observation | `ListSubAgents`, `DismissSubAgent`, `ReopenSubAgent` → `server.go`; `SubscribeTasks` → `task_subscription.go`. Task tool contracts above are not RPC names |
| Tool/decision/profile | `ListTools`, `InvokeTool`, `GetPermissionMode`, `SetPermissionMode`, `GetSessionProfile`, `SetSessionProfile`, `AllowToolCall`, `DenyToolCall`, `AcceptRollover`, `DeclineRollover`, `GetProviderCapabilities` → `server.go`; `GetToolCall` → `tool_call.go`; `InvokeCapability` → `invoke_capability.go`; `ListSkills`, `GetSkill` → `skills.go`; `SessionModel` → `session_model.go` |
| Context, metrics and export | `GetContextUsage`, `GetCompactionState`, `ExportContext`, `ElideContext`, `ExportImage` → `server.go`; `RegenerateContext` → `context_regen.go`; `GetConversationTurns` → `context_turns.go`; `ProposeContextEdit`, `DeleteConversationTurns` → `context_edit.go`; `GetTokenMetrics` → `token_metrics.go`; `ExportTrajectory` → `trajectory_export.go` |
| Config, routing and runtime | `GetConfig`, `UpdateConfig`, `ListModels`, `GetRuntimeStatus`, `ListRuntimeModels`, `RefreshOnlineCatalog`, `ListRuntimeEndpoints`, `StartRuntimeModel`, `StopRuntimeModel`, `RestartRuntime`, `DownloadRuntimeModel`, `CancelRuntimeModelDownload`, `DeleteRuntimeModel`, `StreamRuntimeLogs` → `server.go`; `UpdateRoutingAssignments` → `routing_settings.go`; `GetModelRAMEstimate` → `model_ram_estimate.go`; `InstallOpenRuntime`, `GetOpenRuntimeStatus` → `open_runtime_install.go`; `ResetSetup` → `setup_reset.go` |
| Cloud and authentication | `GetCloudProfiles`, `SetActiveCloudProfile`, `SetCloudProfileKey`, `UpsertCloudProfile`, `RemoveCloudProfile` → `server.go`; `GetCloudProviders` → `cloud_providers.go`; `ListCloudProfileModels` → `cloud_models.go`; `SetBackupCloudProfile` → `cloud_backup.go`; `StartChatGPTLogin` → `chatgpt_login.go`; `StartClaudeLogin`, `SubmitClaudeLoginCode` → `claude_login.go`; `ReauthenticateCloud` → `cloud_reauthentication.go`; `ResolveAuthentication` → `authentication_gate.go` |
| Hosted MCP | `ListMcpServers`, `AddMcpServer`, `RemoveMcpServer`, `RestartMcpServer` → `server.go` |

Other P services: `Worker` is host↔worker only: `Accounting` → `accounting_stream.go`; `RunTurn` → `worker.go`; `RunTurnWithAuthentication` → `authentication.go`; `RunManagedTurn`, `RunManagedTurnWithSettings`, `RunManagedTurnWithSelection` → `model_authorization.go` (all under `source/server/internal/worker`). `Enterprise` `Login`, `GetStatus`, `Synchronize`, `GetPolicy`, `Logout`, `UseStandalone` map to `source/server/internal/enterprise/rpc.go` and are a separate control plane; the study has no enterprise UI. Do not route desktop turns around the host or emulate unavailable broker features.

**Gap disposition:** Typed bindings, launch/discovery, read-only attachment reconciliation, most settings and tasks are desktop work over existing contracts. For an older agent, fall back only where an existing compatible flow is known, and show unsupported state otherwise. Explicit wire gaps above: no direct remote project-document lookup equivalent to CLI's local read, no dedicated transcript-search endpoint, no observed llama-server tuning patch fields. Search can remain client-side; project document access must not assume remote paths are local. Local vision assignment uses the existing runtime-specific tier patch; the proto comment does not match the server contract. No new protocol is implied by child tabs, transcript rendering, pins, themes, owner Stop or replay; use existing APIs with the correct lifetime and authority.

## Verification and remaining tests

| Area | Existing evidence (source or recorded baseline) | Required desktop evidence — not run in this audit |
|---|---|---|
| Visual / local interaction | [Acceptance record](acceptance.md); `Desktop/Program.cs` `CheckNavigation` checks draft restoration, sample preview/zoom, sidebar overlay, send clearing, recents order/dedup, pins and seeded recap visibility | Repeat 20 comparisons unchanged; separately test installed icons, focus, IME/undo/paste/drop and DPI on macOS, Windows and Linux. No current Windows/Linux acceptance result |
| Registry / navigation / search | `slash/{registry,settings,history,export,model,permissions,runtime}_test.go`; `UI/config_surface_test.go` tab/body focus and overlay precedence; `conversation_search_test.go`, `progressive_resume_test.go` (prepend anchor) | Verify command/menu reachability, keyboard scope, confirmed delete and history pagination; 10k rows, stable anchors and bounded incremental rendering |
| Connection / ownership / input | `S/{attach,generation_attachment,events,tool_call,input_request_attachment,authentication_gate,cloud_reauthentication,terminal_attachment}_test.go`; `UI/{conversation_attachment,permission_decision_origin,input_requests,authentication,rollover}_test.go` | Typed protocol fixture and actual local/remote agents; bad credentials/version; simultaneous CLI; loss during send and observation; exact persisted ordering, stale/denied requests, no observer authority or duplicate execution |
| Tasks | `S/task_subscription_test.go` isolation, progress paging/cursors, dismissal and interruption; `S/{task_completion,cancel_closing_tasks}_test.go`; `UI/{task_pane,task_feed_reconnect,task_wait_steer,quiet_tasks}_test.go` | Switch, dismiss/reopen and disconnect without stop; explicit stop, reconnect without duplicates, interrupted task after agent restart, owner approval and single completion follow-up |
| Images | `UI/{clipboard_image,image_paste,prompt_image_undo}_test.go`; `S/export_image_test.go` scoped lookup/missing/ambiguous IDs and store lifecycle; vision audit documents deterministic coverage, not a live model run | Fixture and actual agent ordered image round trip after restart/deleted source, exact bytes, bounds and corrupt fixtures, route availability and reattachment; no secret payloads in acceptance logs |
| Settings and models | `UI/{settings_async_commit,runtime_open_model,runtime_dashboard_catalog,theme_apply,token_metrics_theme}_test.go`; `S/{session_model,routing_settings,cloud_profiles,mcp_host,context_edit}_test.go` | Nine screens with agent read-back, concurrent sparse edits, credentials and key masking, unsupported fields and restart, model download/cancel, MCP failures, themes after relaunch; packaged smoke and simultaneous CLI regression |

This is a source audit only: no build, prototype rerender, live agent call or test suite was executed. See [acceptance.md](acceptance.md) for the reference commands and release gates.

## Production shell

Study references above now resolve under `source/clients/desktop.study`. The new `desktop/MainWindow.axaml` uses compiled bindings, native draft editing and theme resources. Sidebar, preview and footer are partial; history is not connected and sending is disabled. Do not count the study interactions as production features.

Phase 2 update: explicit `--address` selects the endpoint for the sidebar and SetCloudProfileKey service. As requested, ordinary connections follow current terminal behavior, including plaintext on trusted networks; no desktop-only key restriction. Credential isolation and development launcher restrictions remain. Settings UI and authenticated pinned connections pending.

Phase 2: --dev-host now accepts the same selection as the CLI, requires private token verification (macOS/Linux), confirms enrollment and distinguishes deliberate release from disposal. Live macOS test passed; automatic recovery, Windows private-file verification and observer rendering remain open.

Phase 2: TranscriptControl and TranscriptRows tested in isolation for variable height, prepend anchoring and incremental updates. See acceptance.md. Not yet connected to live events.

Phase 3: selected chat now reads viewport-first persisted text into the virtualized transcript, with older streaming and unary resume fallback. Ordered rich blocks, live turns and replay reconciliation remain open.

Phase 3 partial: ordinary new chat Send uses StreamProcessRequest, Stop cancels its own request. Existing history not created here and pinned chats are read-only pending ownership checks. Tool and token rendering tested with synthetic events. Permission and authentication notices do not yet offer decisions.

Live desktop service: local llama-server stream and same-process saved text resume passed (see acceptance). Pinned Send from the window remains separate.

Image persistence: verified live ordered text/PNG/text and byte recovery after both processes restarted. Graphical integration remains open.

Phase 3: explicit pinned --observe viewer uses new ObserveReply (97th Agent method) without acquiring control. No viewer writes. Live text and saved fallback tested separately; reconnect and native simultaneous use pending.

Live terminal observation: verified foreground text and completion via ObserveReply against an active CLI, with a native viewer also running. See acceptance.md. No visual or reconnect claim.

Viewer reconnect: bounded resume on the same continuous terminal only. Tested separately with Go dispatch and desktop HTTP/2 fixture. Not owner-send retry.

Live read-only reconnect passed with a real terminal and signed agent after dropping only the test viewer connection (see acceptance). Owner recovery remains separate.

Pinned owners open their selected chat and can send after successful history loading. Other chats stay read-only. Live owner send, reattach and explicit cancellation passed. Automatic owner reconnect and creation of additional pinned owners remain open.

Sidebar groups by agent project string, pins above projects, shows up to eight unpinned explicit opens outside search. Device-local preference scope uses hashed endpoint or pinned store identity. Rename, deletion and responsive layout remain pending.

Phase 4: Sidebar overflow → Rename uses RenameConversation and updates titles after confirmation only. Permanent deletion and changes to agent deletion safeguards deferred by user; no delete action.

Phase 4: scroll position follows a chat by row ID and inset in memory. Restoration requires matching row IDs; temporary live IDs may not survive persisted reload.

Phase 4: automatic projects-first collapse and manual toggles; per-chat native text editors, send gesture property (settings UI pending), saved inline image thumbnails, Fit/100% and per-chat preview selection. Encoded budget 64 MiB per history; decoder limits 32 MiB, 16 megapixels and 16,384 per side. No picker or drop yet.

Owner Send: on Unavailable the desktop attempts bounded same-pin reattachment. Check saved messages stages a full history read before replacing partial output. No replay of interrupted writes. Idle connection loss remains open.

Phase 5 partial: initiating desktop turns offer Allow once and Deny for advertised exact prompts only. DecideToolPrompt matches the pending request under lock. No legacy retry or persistent grants. The terminal retains its existing methods. Background and observer prompts are not actionable here.

Ordinary DecideToolPrompt requires a private 32-byte one-use proof on the initiating stream. Pinned sessions retain terminal checks. No fallback to legacy approval. This does not secure legacy methods or encrypt the transport.

SubscribeTasks: partial. Read-only task progress, local Close and Reopen tabs per window (user choice), no dismissal or stop on close. Feed loss shows unknown status and offers cursor retry. Saved child transcripts and explicit shared visibility commands remain open.

Saved task messages: GetTaskMessages reads a bounded recent window for an exact parent/task/child. Tool payloads and reasoning excluded; ordinary message text is not a general secret scrubber. Older agents remain progress-only.

Production update: selected conversation recap and sidebar tooltip use agent text with best-effort post-turn refresh. Settings retains the workspace, caches separate scroll viewers and uses GetTokenMetrics and GetContextUsage. Other pages remain disabled at this checkpoint. Page control retention tested; exact scroll offsets and native focus still need verification.

General: watchdog and shutdown use sparse patches and read-back; pinned configuration stays read-only. Approval mode uses a separate agent-wide confirmation, recheck and read-back. Viewers excluded. No atomic compare-and-set or continuous mode updates.

Cloud accounts (partial): create-only ChatGPT and Claude sign-in follows terminal auto-open on user initiation, with manual fallback and selected agent shown. Account management remains open.

Cloud inventory: GetCloudProfiles supplies names, providers and active selection. Account editing, removal and routing remain separate.

New sign-ins request activation when no active account was listed. Removal follows the terminal confirmation and RemoveCloudProfile call, refreshes the list after uncertainty, and never retries automatically.

Appearance: six built-ins, 12–24 DIP composer size, platform send chord with optional Shift or button only. Explicit device-local save independent of terminal configuration. Custom themes pending.

Appearance imports terminal YAML from the file picker. Same-name imports automatically replace custom themes in the shared themes directory per user instruction. Built-ins reserved. Flat hex color maps only, 64 KiB limit.

Theme selection and import persist immediately. Delete removes the selected custom YAML without confirmation and persists cr4k3r_j4x on desktop, matching settings_page.go. Font and shortcut changes still require Save.

Appearance edits and saves all 28 CLI color keys. Built-ins require Save As. Only keys mapped in Palette affect the desktop preview.

Runtime: sparse selection for ollama, llama_server and mistralrs with read-back and managed readiness checks. Pinned settings read only. Setup, restart and process controls still outstanding.

Composer: pasted local image paths use CLI-style markers with ordered thumbnails. Non-image mixtures stay text. Up to 16 files per paste, 20 MiB each and 32 MiB per draft including undo history.

Bitmap clipboard paste verified on macOS arm64 with native window and generated bitmap; physical shortcut pending.

Attach images and editor file drops share local validation and insert ordered markers at the editor selection. Desktop does not request a move. Native picker/drop interaction pending.

MCP: desktop lists state and tool counts and uses CreateMcpServer after explicit review for stdio commands and arguments. Duplicate guard covers hosted and persisted names under the manager mutation lock. No fallback to replacing Add on older agents. Legacy clients unchanged. Environment editing, remove and restart pending.

MCP Remove and Restart now require review and the listed registration ID. Older agents without the ID show no actions. Agent checks hosted ID and saved launch config under its mutation lock. No retry by name. This does not lock out external file editors.

All nine Settings pages now open. Routing reads GetCloudProviders, guards whole-draft changes with CompareAndUpdateRouting, checks cycles and reads back. Pinned sessions read only; no unguarded fallback. Local models has searchable, virtualized read-only inventory; lifecycle actions, downloads and slot changes not covered. This does not establish visual or functional parity.

Production offline captures compared across both themes; settings navigation and layout differ from the study. See acceptance.md.

Restored grouped Settings menu, icon paths, selection highlight and top navigation. Offline page contents still differ from study.

Runtime footer: GetOpenRuntimeStatus and SubscribeEvents report shared agent readiness, not process activity. Lost updates are marked unavailable; automatic resubscription remains open. No independent startup policy or desktop process control. Prototype autostart remains unsupported.

Live tool presentation: Read and answer verified through workspace and saved reply (LiveToolTests); not a full tool-format audit.

Chat model: ChangeOwnedSessionModel requires an existing attached owner and rechecks before persistence under the takeover lock. SessionModel advertises support; legacy commands unchanged. This is not a retrofit of legacy authorization.

Desktop Chat model: hydrated idle pinned owner may confirm tier or clear. Older status without supports_owned_change stays read-only; no legacy mutation fallback. Direct catalog selection remains separate.

Individual task stop: StopOwnedTask is available only to an attached pinned owner for a direct running child. Confirm the exact target. The feed reports the outcome; closing a tab does not stop work. Older agents offer no direct button.

Local models: select or clear the active runtime’s six tier slots through sparse UpdateConfig. Viewer and pinned writes blocked. Recheck inventory and effective assignment before writing; no atomic compare-and-set. Clear reports the effective value, not proof of override absence.

Native restart: production MainWindow restored the ordered image and both bitmap sizes after source removal and agent and client restart. See acceptance.md for the two-process procedure.

Approval alerts: In the packaged Cercano.app, press Command-comma and select General. Look for the Approval alerts switch below the This Mac heading. This Mac is not a submenu. The switch defaults to off and is hidden when the native notification library is absent (including ordinary dotnet run builds). The separate macOS System Settings → Notifications page controls system permission, not this preference. Only explicit enable requests authorization. Generic inactive-window alert only; Review approval in the workspace switches to the pending chat on demand. No notification actions.

Runtime footer update: supersedes the earlier resubscription gap for transient Unavailable. Retry the read pair after 0.5, 1 and 2 seconds on the same session. No runtime process or transport replacement by the status reader. Long outages can still leave updates unavailable.

Shared multi-client and profile concerns are [deferred for joint review](multi-client-followup.md), not desktop parity blockers.

In-turn authentication: desktop advertises recovery for credential-enabled sends. Uses existing ReauthenticateCloud, ResolveAuthentication and manual Claude code flow. Retry-safe fallback only; no agent changes or replay of interrupted turns.

Saved images: missing and malformed data offer replacement in the draft, separate from turn and history limits. No expiry inferred.

Project groups fold per window; search reveals matches without changing stored folding. Recap uses study margins and selectable text.

Find in chat: Cmd/Ctrl+F searches loaded user and assistant text in the displayed transcript. Enter/Shift+Enter wrap by occurrence and scroll to the matching row. No additional agent reads. In-row highlighting remains open.

Jump to latest: main and task transcripts expose this action while not following. Closing Find preserves the reading position. Search retains one index entry per matching row.

Cloud accounts: masked, undo-disabled key entry for existing API profiles via SetCloudProfileKey. No stored key read. Use the named account rather than entering /cloud or /config in chat. Agent transport unchanged.

Local models: select a managed download to download, retry, cancel or confirm permanent deletion. The confirmation names the agent, runtime and model. Ambiguous display names disable deletion. Progress is refreshed on demand.

Runtime: explicit confirmation identifies the agent before InstallOpenRuntime for llama_server. Progress counts only; independent readiness probe. No automatic switch, restart, retry or pinned installation.

Runtime → Ollama: user chose plain HTTP(S) host and optional port only. Confirm agent and inference destination, recheck and read back OllamaUrl separately from runtime selection. Other saved formats hidden and read-only. No atomic compare-and-set or connectivity claim. Agent logging unchanged.

Installed startup: both clients use agentclient.DiscoverInstalledEntry and SelectInstalledSession. Resolve cercano from the process PATH and follow symlinks. Finder may have a different PATH. No singleton fallback on selection or authentication failure. Explicit endpoints bypass discovery.

Startup update: explicit `--session` reopens a pinned selection without discovery. The development launcher still requires `--dev-host`. Packaged macOS default discovery and release passed with staged installed layout; see acceptance for worker cleanup and Finder limitations.

Runtime scope clarification (2026-12-21): approved extension to GetConfig and UpdateConfig for llama-server context window and GPU offload. Desktop requires supports_llama_settings, checks changed values before and after sparse save, and leaves pinned sessions read-only. Not an atomic conditional update. Agent restart required; no automatic startup policy change.

Main chat sends use the process working directory like the terminal unless viewport resume provides an absolute DevWorkDir. Debug advertisement follows that override; sidebar ProjectDir is not execution authority. Finder may supply a different working directory than a shell.

Development mode: /d and /dev use the shared Go repository resolver and kickoff through desktop-launch --dev-repo. No discovery on this path. Applies to idle text commands; busy queue and /debug controls are separate gaps.

Pinned New chat acquires and attaches a fresh owner on the same agent before switching. Old transport detaches without deleting or releasing history. Return to my chat remains available from saved history. No implicit stop of active foreground work. Folder shown in footer; /debug simulation commands not forwarded.

Managed chat resume: explicit Resume chat on saved history targets the latest compatible publication. Contained recovery matches terminal confirmation (host-wide interruption, single-use, destination recheck, no automatic retry). Selecting history alone does not transfer control. Separate same-host terminal takeover is not implied.

Managed attach and resume: same-host terminal takeover requires a separate confirmation for the exact conflicting terminal. Only one attachment receives the takeover header. No viewer or automatic recovery takeover.

Owner attachment revocation: a denied standing stream marks the previous desktop chat as no longer controlled; transport interruption alone does not establish takeover.

Selected messages: `/c` opens Context. The owner can request a proposal, review saved turns and explicitly remove only those IDs. No whole-chat deletion. Existing agent admission rules apply.

Processing setup: `/setup` or General → Processing setup opens the four terminal modes. Review identifies the shared agent. Pinned settings remain read-only. This is not the full guided setup wizard. Recheck and readback are not atomic with UpdateConfig.
