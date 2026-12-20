# Cercano native desktop client

Work only in the retained feature/avalonia-desktop-client worktree. Keep main unchanged. No push, merge or landing. Make small local commits with tests and update this plan, the parity matrix and acceptance evidence as each unit finishes. Distinguish implemented, tested, blocked and deferred. Do not mark an unrun check passed.

## Phase 1 — Establish the baseline

Objective: preserve the design and identify every terminal feature before production edits. Files: efforts/avalonia-desktop-client/{architecture,feature-parity,acceptance}.md, docs/features/desktop, source/clients/desktop. Tests: reference inventory and repeatable prototype launch and captures.

- [x] Confirm feature branch, clean scope, ancestry of 00c1d3bd2 and 66d38c7af and the exact settings delta from f0b397dd9. Apply that reviewed delta to the feature branch only, preserving planning files; stop on unexpected conflicts.
- [x] Complete the source and document audit against the running macOS prototype, both workspace images and all nine settings pages in both palettes. Record viewport, scale, fonts and reference paths. Preserve originals.
- [x] Write architecture.md covering client and agent responsibilities, connection and turn lifetimes, state ownership, rendering, storage, permissions and compatibility. Document actual cancellation and replay behavior from source.
- [x] Write feature-parity.md mapping terminal commands, shortcuts, menus and flows to desktop interactions, source symbols, protocol support, gaps, implementation and test evidence. Cross-check CLI registration, agent handlers, vision and task documentation. Write acceptance.md with fixtures, procedures, failure cases and platform evidence fields.

## Phase 2 — Connect the native shell

Objective: open a real agent session without changing the approved appearance. Files: source/clients/desktop project, Program.cs, Theme.cs, views, view models, services and desktop tests; source/proto/agent.proto as generation input. Tests: build, reference renders, binding generation, handshake and lifecycle integration.

- [x] Verify latest stable compatible Avalonia against .NET, control and headless dependencies. Pin compatible versions and compare prototype renders before and after upgrade.
- [~] Generate C# gRPC types from canonical definitions. Compose injectable services and reusable controls with compiled bindings and resource-backed themes. Isolate sample data, local sends and fixture assets in tests or design mode.
- [~] Match source/server/pkg/agentclient and CLI discovery, launch, authentication, version negotiation and reconnect. Test local launch, explicit loopback and remote attach without launch, rejected credentials, incompatible agents and simultaneous CLI use. Preserve release versus disconnect and shutdown rules.
- [x] Prove virtualized variable-height history and incremental text updates with long mixed transcripts. Instrument realized rows and updates per chunk; verify stable scroll anchors and no whole-history reparse.

## Phase 3 — Prove the first real conversation

Objective: prove the full user path before broad parity work. Files: desktop navigation, transcript, composer and session services, desktop integration tests; canonical proto and server handlers only for demonstrated gaps. Tests: real local agent, remote endpoint and concurrent terminal observer.

- [~] List and create conversations. Load the viewport first where supported, backfill older turns and handle older agent capabilities. Separate persisted history from AttachConversation replay and live events.
- [~] Send with StreamProcessRequest, show incremental text, tools, errors and completion. Test explicit owner cancellation separately from closing an observation. Prevent duplicate sends after ambiguous disconnects.
- [~] Close and reopen, resume, verify exact turn order and counts, reconnect mid-stream and observe a terminal-owned turn without taking control. Record actual agent and model results, not fixture responses.
- [x] Verify saved inline image recovery early with text/image/text, deleted source file and both processes restarted. Compare PersistedTurn.ContentJson bytes and order; do not depend on ExportImage IDs. Track any discrepancy before extending previews.
  Viewer continuity checks passed in agent and desktop integration fixtures. The live viewer also resumed after a forced disconnect during a terminal reply. Owner recovery remains open.

## Phase 4 — Complete workspace and editing

Objective: preserve independent work across chats. Files: desktop Navigation, Transcript, Preview, composer, preferences and tests. Tests: state transitions, native macOS editing, image limits and visual comparisons.

- [~] Implement project grouping, filtering, pins and explicit-open Recents per device and agent, rename, delete and remaining audited conversation operations. Test deleted references, agent switches and projects-first collapse.
- [ ] Preserve drafts, selection, scroll, preview and focus per chat. Test newline, configurable Command/Control+Enter, undo, selection, input methods, clipboard, picker and drop with ordered attachments.
- [ ] Bound decoding and cache use. Support thumbnail and full preview, explicit selection and extensible preview types without opening server paths. Repeat restart test through the actual interface; distinguish corrupt, unavailable and expired data.

## Phase 5 — Tasks, approvals and status

Objective: match live agent activity without granting observers control. Files: desktop task, notification, approval and footer services and views; source/proto and source/server where needed. Tests: concurrent clients, permission races, cursor replay and lifecycle failures.

- [ ] Integrate SubscribeTasks snapshots and progress, child transcripts, dismissal and reopen. Test feed loss, restart interruption, tab changes and close without stopping execution. Keep task tools distinct from public RPCs.
- [ ] Show server recaps, events and pending questions without stealing focus. Resolve only authorized approvals, including deny, stale and already-resolved cases. Test observer restrictions and redaction.
- [ ] Wire model selection, connection, usage and status. Complete outstanding terminal actions from the matrix. Keep machine-control features behind the shared broker; record unavailable dependencies rather than simulating them.

## Phase 6 — Native settings and themes

Objective: make all approved pages functional. Files: desktop Settings, InferenceSettings, WorkspaceSettings, Theme and preferences; canonical proto, server config handlers, generated bindings and tests. Tests: sparse updates, compatibility, restart, theme persistence and page navigation.

- [ ] Preserve shortcut, Back, Escape, page scroll positions and chat state. Connect General, Cloud accounts, Routing, Runtime, Local models and MCP to authoritative services. Test secret handling, routing cycles, all runtimes including mistralrs and restart restrictions.
- [ ] Close verified llama-server control gaps with backward-compatible agent changes and validation. Test old clients and agents, concurrent unrelated edits, failed saves and read-back. Never claim unsupported changes succeeded.
- [ ] Connect Appearance, Token metrics and Context. Preserve default and Daylight; cover six terminal themes and custom edit, save, clone, import and delete using existing preference conventions. Verify persistence across launch.

## Phase 7 — Release verification

Objective: demonstrate parity and native behavior on each target. Files: desktop tests, CI and packaging definitions, screenshots and effort documents. Tests: deterministic headless, native, integration, server and CLI regression suites.

- [ ] Compare workspace and nine settings pages in both palettes under pinned rendering conditions. Investigate differences before updating any reference. Recheck scrolling and streaming under long sessions.
- [ ] Add desktop build and test automation. Verify packaged launch, local and remote connections, keyboard, clipboard, input methods, window behavior and notifications interactively on macOS first, then Windows and Linux. Record unavailable environments explicitly.
- [ ] Run affected Go and desktop suites, protocol compatibility and simultaneous-client regression tests. Reconcile every matrix row with evidence, document remaining gaps and retain the feature worktree for review.
