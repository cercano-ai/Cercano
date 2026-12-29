# Cercano Agent

Cercano is a standalone AI coding agent with a terminal interface, built-in
delegation, configurable inference routes, and persistent conversations. The
setup below uses the terminal client. To try the Avalonia desktop client with
the shared agent, start with the [macOS build and launcher](../features/desktop/launch.md)
and the [internal beta guide](../features/desktop/README.md).

Start with the **[feature guide](features/README.md)** for what makes Cercano
different and why each capability matters. This page covers setup, commands,
and the agent architecture. See [independent delegated tasks](independent-tasks.md)
for dispatch receipts, task controls, child lifetime, and completion handling.

Looking for the external co-processor integration? It is
**[deprecated for now](../co-processor/README.md)**; its historical instructions
are preserved separately.

The standalone Cercano agent is a daily-driver AI coding assistant with native tool calling, a terminal UI, and a headless mode for scripts and CI. It supports managed llama-server (the default), optional mistral.rs, Ollama, and cloud provider profiles. See [routing](../cloud-routing.md) for account and task configuration.

## Set up and use Cercano as a standalone agent

This is the fast path from a fresh clone to a working agent. The five later
sections ([What you get](#what-you-get), [Quick start](#quick-start),
[Permission modes](#permission-modes), [Slash commands](#slash-commands),
[Cloud setup](#cloud-setup)) go deeper on each piece — this is the map.

### 1. Prerequisites

- **Go 1.26** (to build the server and CLI — they're separate Go modules under `source/`).
- **A model to talk to.** Pick at least one:
  - **Local inference:** managed llama-server, optional mistral.rs, or [Ollama](https://ollama.com), with a compatible model. Local inference has no provider per-token fee; downloads and network tools are not offline. See the [runtime guide](features/integrated-local-runtime.md).
  - **Anthropic Claude:** a direct API key or built-in Claude subscription sign-in (Max/Pro). [Meridian](https://github.com/rynfar/meridian) is an optional proxy route.
  - **OpenAI-compatible** (OpenAI, Gemini, Groq, …) via an API key, or **ChatGPT** via a Plus/Pro subscription sign-in.

You need Go plus one model source. Everything else is optional.

### 2. Build the dev launcher

The development wrapper publishes immutable generations and acquires an
authenticated development host. Normal compatible-state launch does not disrupt
existing hosts; a legacy-store offline upgrade requires explicit confirmation
and can interrupt work. See [self-development build instructions](self-dev.md#layout--build)
for module builds and build-only publication, and [development generations](development-generations.md)
for preparation, exact reconnect, and replacement review.

Generate (or update) a wrapper (the absolute destination's parent must already exist):

```bash
make -C source/server launcher LAUNCHER_DEST=/absolute/path/cercano
```

The installer embeds this checkout's root, overridable with `CERCANO_REPO`. It
atomically installs — or replaces — the destination file/symlink, so the same
path can be updated in place; generate a fresh candidate path if you want to
review a new launcher before replacing `~/bin/cercano`. Generation does not
launch anything or add it to `PATH`.

### 3. Run it

```bash
/absolute/new/path/cercano
```

The default state is `~/.config/cercano`, using ordinary config and history in
place, **not isolated state**. For isolation, select a new canonical absolute
`CERCANO_DEVELOPMENT_STATE` with the prerequisites in the linked guide.

This development wrapper runs the generation's CLI, not the same-name packaged
agent server. For Homebrew/release installs, launch `cercano-cli`; bare `cercano`
is the server. Do not use the development wrapper to invoke server subcommands.
To run the server directly from a module build, use
`source/server/bin/cercano agent` from the checkout root.

### 4. Point it at a model

- **Local:** open `/config` → Runtime / Local Models, select a backend and compatible model, and configure Local task routes. Runtime installation and routing are separate settings.
- **Cloud:** open `/config` → **Cloud** and add a provider profile — Anthropic, an OpenAI-compatible endpoint, or a ChatGPT subscription sign-in. Use **Add another account** to save independent sign-ins for the same provider. In **Routing → Primary**, select the preferred account and an ordered list of backups. Quota exhaustion advances through that list and stays on the next account, with no cooldown or automatic return; exhausting every account stops the request. Authentication errors retain their existing recovery prompts. See [Cloud setup](#cloud-setup) below for the details and config-file examples.

### 5. Talk to it

Type a prompt and hit Enter. The agent decides on its own when to read files,
grep, run commands, or edit code. Confirmation depends on the tool tier and your
[permission mode](#permission-modes) (`permissive` by default). Switch modes
any time with `/strict`, `/permissive`, or `/bypass`.

### 6. Or run it headless

For scripts, CI, or driving Cercano from another agent, invoke the server
binary's `run` command, not the development launcher. For release installs, use
`cercano run`; for a server module build (from the checkout root):

```bash
source/server/bin/cercano run "list the markdown files in this directory"
source/server/bin/cercano run --auto-allow "add a TODO line to the top of README.md"
source/server/bin/cercano run --conv my-session "continue where we left off"
```

Stdout is the assistant's answer; stderr carries progress and errors. Exit codes:
`0` success, `1` connection/stream errors or no assistant output, `2` usage error,
`3` a confirmation was denied automatically (the default without `--auto-allow`).

That's the whole loop. The rest of this document is reference detail on each
piece.

## What you get

- **Terminal CLI** with retro Team17 chrome (amber + lime + cyan on charcoal), animated splash, slash commands, live context-window meter, and folded tool-call entries
- **Headless one-shot mode** (`cercano run "prompt"`) for scripts, CI, and other agents
- **Native tool calling** through the provider's structured tool channel (Anthropic `tool_use` blocks, Ollama `tool_calls`) — no JSON-in-text parsing
- **Three permission modes** controlling when the user is prompted before destructive work
- **Conversation persistence** in SQLite with structured tool-call history for `/resume`
- **Pluggable cloud + local providers** behind a shared interface

## Quick start

### Install the dev launcher

Follow [Build the dev launcher](#2-build-the-dev-launcher) above for explicit
launcher install/update (`LAUNCHER_DEST` is required), and
[self-development](self-dev.md#layout--build) for module build outputs and
checkout launch examples. The wrapper runs the CLI; invoke the server module
binary directly for server subcommands. The default `~/.config/cercano` is not
isolated; choose `CERCANO_DEVELOPMENT_STATE` deliberately.

### Interactive mode

```bash
cercano
```

Type a prompt. The agent decides whether to use tools (Read, Glob, Grep, LS, RunCommand, Edit, Write, plus git operations). For ordinary built-ins, W-tier calls require confirmation in strict mode; X-tier calls require it in strict and permissive modes. MCP tools and explicit human-handoff tools have additional gates. See the permission table below.

### Headless / scripted mode

Use the server binary, not the development launcher. The paths below are for a
server module build, run from the checkout root; for a release install, use
`cercano run` instead.

```bash
source/server/bin/cercano run "list the markdown files in this directory"
source/server/bin/cercano run --auto-allow "edit README.md and add a TODO line at the top"
source/server/bin/cercano run --conv my-session "continue where we left off"
```

Stdout carries the assistant's text response. Stderr carries progress diagnostics
(tool calls, exec status) and errors. Exit codes: `0` success, `1` connection/stream
errors or no assistant output, `2` usage error, `3` a confirmation was denied
automatically (the default without `--auto-allow`).

## Permission modes

This table describes the ordinary model-driven built-in tool gate, using the
tool's effective tier (which can depend on its arguments). It is not a blanket
authorization guarantee or the policy for direct `/tool` calls.

| Mode | R-tier | W-tier | X-tier |
|---|---|---|---|
| `strict` | silent | confirm | confirm |
| `permissive` *(default)* | silent | silent | confirm |
| `bypass` | silent | silent | silent |

Switch with `/strict`, `/permissive`, `/bypass`, or `/mode <name>`. Successful
server updates persist to `~/.config/cercano/permissions.yaml`; the CLI updates
its status chip optimistically, so the chip alone does not prove the save succeeded.

Additional boundaries apply: MCP W/X calls use their allowlist policy (X always
confirms outside bypass); session-model changes and explicit human handoffs can
still prompt in bypass. Recognized WIP-consuming `git stash` commands require
confirmation regardless of mode or delegated tool grants. Explicitly preauthorized
tools can skip the ordinary gate; profile fences and watchdog checks remain
separate. Direct `/tool` calls use CLI-local confirmation as described below.

## Slash commands

| Command | What it does |
|---|---|
| `/d [repo-path]` (alias `/dev`) | Development mode — point the session at the Cercano repo and prime the agent to work on itself |
| `/tools` | List the agent's registered tools |
| `/tool <name> <json>` | Invoke a tool directly; cached W/X calls queue CLI-local confirmation in every mode (including bypass); approval calls unary `InvokeTool` |
| `/strict` `/permissive` `/bypass` `/mode <m>` | Change permission mode |
| `/history` | Pick a past conversation to resume |
| `/resume [id]` | Resume by conversation id; without an id, open the conversation picker |
| `/rename <title>` or `/rename <id> <title>` | Rename the current conversation, or the specified conversation when `<id>` is exactly 24 hexadecimal characters; titles may contain spaces |
| `/clear` | Clear displayed messages and start a new conversation ID; retain the old stored conversation |
| `/color <name|hex>` | Change the prompt border accent color |
| `/config` | Open the settings page (or `/config <key> <value>` to set one value directly; `/config show` to print current config) |
| `/s` `/settings` | Open the settings page (sectioned: local model, cloud, routing, permissions, UI/theme) |
| `/theme` | Open settings to switch/edit the color theme |
| `/cloud` | List saved cloud profiles; edit profiles in `/config` → **Cloud** |
| `/context` | Read the project’s `.cercano/context.md` |
| `/c` | Open the active conversation context viewer |
| `/compact` | Compact the conversation's context incrementally (digest the backlog, keep existing summaries) |
| `/context-regen` | Rebuild the conversation's context from raw turns (clears state, re-runs compaction) |
| `/clear-compacted-context` | Drop the compacted summaries and rehydrate the context from raw turns — no re-summarization (recovery when a broken summarizer produced a bad/empty compacted layer) |
| `/elide-context` | Stub all tool outputs in the context so far — LLM-free token reclaim. In-memory and send-view only: raw turns untouched, resets on agent restart; tool results after the command stay intact |
| `/mcp` | Open MCP configuration; subcommands add/remove/restart hosted servers |
| `/help` | List registered slash commands and their help text |
| `/quit` | Quit (or press Ctrl+C twice) |

## Cloud setup

See [cloud-profiles.md](cloud-profiles.md) for full profile management and the `/cloud` CLI commands.

The agent supports multiple cloud providers:

### Supported cloud providers

- **Anthropic** — via direct API key or Meridian (Claude Max OAuth)
- **OpenAI-compatible** — OpenAI, Gemini, Groq, and others (see [cloud-openai.md](cloud-openai.md#5-openai-compatible-endpoints) for endpoint examples and setup)
- **OpenAI (ChatGPT subscription)** — sign in with a ChatGPT Plus/Pro account instead of an API key (unofficial; see below)
- **Local** — managed llama-server, optional mistral.rs, or Ollama (no cloud API key needed)

### Providers

### Meridian (Claude Max via OAuth)

Add an Anthropic profile in `/config` → Cloud Providers → **+ Add provider…**
and configure its endpoint and credentials.
For Meridian, use your running proxy endpoint (commonly `http://127.0.0.1:3456`).
Use profile-scoped quality selections in [cloud routing](../cloud-routing.md),
not legacy top-level `cloud_model` mutations.

The Anthropic provider can stream through a running Meridian proxy using its
configured endpoint and credentials. Proxy-side subscription handling and turn
limits depend on the Meridian version; they are not enforced by Cercano.

### Mistral API accounts

Mistral has a provider preset, authenticated account-filtered model selection, and
an explicit combined Mistral catalog within Cloud Providers. Metadata and runtime
evidence remain account-specific. See [Mistral setup and verification status](mistral.md).
The provider remains labeled untested until separately authorized live checks pass.

### Direct Anthropic API

Add an Anthropic API-key profile in `/config` → Cloud Providers → **+ Add provider…**; use its default API endpoint. `/cloud` lists profiles, selects an existing profile, or stores its key; it does not create profiles.

### ChatGPT subscription (device-code OAuth)

Authenticate the OpenAI provider with a **ChatGPT Plus/Pro subscription**
instead of a pay-as-you-go API key. In `/config` → Cloud Providers, open the
**openai (responses)** row and choose **sign in with ChatGPT**; the setup
wizard offers the same under the OpenAI provider. A device code + URL appear
— approve them in your browser and the agent stores the OAuth tokens in your
keychain (refreshing them automatically) under a `chatgpt` profile
(`flavor: responses`, `route: chatgpt`).

**Unofficial / ToS-gray.** This borrows the Codex CLI's OAuth client id, has no
sanctioned third-party path, can break whenever OpenAI changes things, and
uses the account-scoped ChatGPT-backend model catalog rather than guaranteeing
access to any fixed model list. An API key stays the fully-sanctioned path and is
one keystroke away in the same UI. Design + endpoint details:
[docs/features/chatgpt-subscription-auth/design.md](../features/chatgpt-subscription-auth/design.md).

### Local inference

Select a compatible runtime and model in Runtime / Local Models. To keep inference
local, configure the provider set to the local runtime alone (no cloud profiles);
simply configuring a local model alongside cloud profiles does not prevent other
task routes or network tools from using the network.
Tool and image support depend on the selected model/backend.

## Architecture

```
┌─────────────────┐                ┌─────────────────┐
│   cercano CLI   │                │   cercano run   │
│   (Bubble Tea)  │                │   (headless)    │
└────────┬────────┘                └────────┬────────┘
         │ gRPC                             │ gRPC
         └─────────────┬────────────────────┘
                       │
                       ▼
              ┌────────────────┐
              │ cercano agent  │
              │ (gRPC server)  │
              └────────┬───────┘
                       │
       ┌───────────────┼────────────────┐
       │               │                │
       ▼               ▼                ▼
 ┌───────────┐  ┌────────────┐   ┌──────────────┐
 │ Tool Loop │  │ Conversation│   │  Provider    │
 │ (bounded  │  │  Store      │   │  (Anthropic  │
 │ autono-   │  │  (SQLite)   │   │   / Ollama)  │
 │ mous)     │  │             │   │              │
 └───────────┘  └─────────────┘   └──────────────┘
```

### Provider layer (`internal/llm/`)

Layered abstraction. The shared `Provider` interface exposes `Chat`, `StreamChat`, and `Capabilities`. Per-provider packages own the native wire protocol:

- `internal/llm/anthropic/` — uses `github.com/anthropics/anthropic-sdk-go` v1.51. Custom User-Agent RoundTripper for Meridian fingerprint compatibility.
- `internal/llm/ollama/` — uses `github.com/ollama/ollama/api`.
- `internal/llm/openai/` — Chat Completions, including backend-specific Mistral content normalization.
- `internal/llm/responses/` — Responses API and the ChatGPT subscription route.
- `internal/llm/bedrock/` — Bedrock Converse with AWS credentials.

`internal/cloudfactory` constructs all four cloud wire flavors (`messages`,
`chat_completions`, `responses`, `bedrock`). Subscription routes require the
host credential service; protocol support is not a live availability or account
eligibility guarantee.

The internal `Block` type carries text / `tool_use` / `tool_result` / `image` / `reasoning` and is the lingua franca. Each adapter translates SDK types ↔ `Block`. Image translation is plumbed at the provider layer ([vision-input.md](vision-input.md)); live attachments can also be inspected through `inspect_image`.

**Cloud resilience.** Adapters normalize wire errors into provider-agnostic
classes (`llm.Error`), and `internal/inference/resilience` owns retry/failover
policy. Busy, network, and unknown errors can receive one narrated same-provider
retry, including a narrated mid-answer stream restart. Before content is emitted,
eligible failures can fail over to a configured backup; authentication recovery
has its own gates (see below). Invalid requests normally surface, except recognized
model-unavailable errors; context overflow requires a known larger target window.
Actions are narrated in-band and logged server-side. Primary's
`internal/inference/profilechain` composes bounded ordered account traversals.
Its synchronized, generation-checked active account survives provider rebuilds,
but is in-memory and resets on agent restart. Quota alone advances that shared
state. Secondary retains its single-backup behavior. See
[cloud routing](../cloud-routing.md) for account configuration and
[cloud-failover-audit.md](cloud-failover-audit.md) for the earlier resilience audit.

### Tool loop (`internal/agent/toolloop.go`)

Bounded autonomous loop. Per iteration:

1. Build the tool catalog from `agenttools.Registry` (registered built-in and capability tools).
2. Call `Provider.StreamChat` with the catalog. The agent tool loop uses streaming for provider responses.
3. Accumulate text + `tool_use` blocks from the stream.
4. Partition tool calls by tier:
   - R-tier runs concurrently via goroutines
   - W/X-tier serializes through the permission gate
5. For each W/X call requiring confirmation, emit a `PermissionRequired` streaming event; wait for the client's `AllowToolCall` or `DenyToolCall` reply via the `PendingDecisions` map.
6. Execute the allowed tools. Each result becomes a `tool_result` block, fed back as a user message.
7. Track guards: 3 consecutive counted iterations of all-errored calls abort; iterations with watchdog intervention do not advance or reset that counter; the configured tool-loop iteration limit caps round-trips (see `pkg/config` defaults); ordinary permission denial ends the turn. A “chat about this” redirect continues for ordinary tools but ends session-control transitions; watchdog escalation denial blocks the action without this immediate turn-end.

### Autonomous run completion

Autonomous mode records meaningful decisions as an audit trail, not a queue for
retroactive approval. When the approved brief is satisfied, the agent presents
results, verification, and remaining limitations, then calls
`request_autonomous_exit`. One confirmation marks the run completed and leaves
autonomous mode; declining leaves it active. Settled decisions are not replayed.
New high-risk choices and unresolved blockers must be raised when they arise.

The former `complete_autonomous_review` tool is retired. New runs transition
straight from `running` to `completed`; persisted `review_pending` runs from older
versions can finish through the same completion action. Their decision history
is preserved. Completion-record writes precede the profile change, with attempted rollback
of the record if the profile change fails; rollback failures are reported.

### Built-in tools (`internal/agenttools/`)

Selected built-ins are exposed with standalone aliases (Read, Write, Edit, LS,
Glob, Grep, RunCommand). This is a core inventory, not the full capability catalog:

| Name | Tier | Action |
|---|---|---|
| `Read` | R | Read a file (text only; refuses binaries) |
| `ViewImage` | R | Load an image file (PNG/JPEG/GIF/WebP) and place its pixels in front of the model |
| `LS` | R | List directory contents |
| `Glob` | R | Glob-match files (no `**` in V1) |
| `Grep` | R | Search files for a regex |
| `stat_file` | R | File metadata |
| `git_status` | R | `git status` |
| `git_log` | R | `git log` |
| `Write` | W | Atomic file write |
| `Edit` | W | Find/replace in a file (refuses ambiguous/zero/no-op matches) |
| `RunCommand` | W | Execute a program and argv (shell only when explicitly invoked; stdout and stderr each capped at 16 KiB; timeout-aware) |
| `git_add` | W | `git add` |
| `git_commit` | W | `git commit` |
| `rm_file` | X | Delete a file (refuses directories) |
| `git_push` | X | `git push` (uses `--force-with-lease` when force-requested) |
| `git_reset_hard` | X | `git reset --hard` |

### Persistence (`internal/conversation/`)

SQLite via `modernc.org/sqlite` (pure Go). Each turn is a row in `turns`; `content_json` stores an ordered array of internal `llm.Block` values, not a provider-native wire payload. Resume reloads the transcript and rebuilds session state. Provider-facing history is reconstructed with text fallback for missing/invalid block JSON and repair of unmatched tool calls/results; compaction can replace older history with summaries. Adapters then translate the internal blocks to their wire formats. Renaming persists a user-chosen title, including before the first turn, protected from automatic title replacement.

### Permission gating

For **model-driven calls**, the decision is agent-side. Clients render `PermissionRequired` and forward `AllowToolCall` / `DenyToolCall`. Delegated preauthorization can skip ordinary mode gates; WIP-consuming `git stash` adds a forced confirmation independent of mode/grants. A prior human-approved watchdog escalation avoids a duplicate prompt. Session-model changes and explicit human handoffs have additional gates.

Direct `/tool` is different: the CLI checks its cached tier, runs R-tier (and unknown-tier) calls directly, and queues local confirmation for W/X even in bypass. Approval invokes the unary RPC; denial does not invoke it. `InvokeTool` itself directly executes the registry tool without the tool-loop permission gate. Tool-specific validation can still fail; this RPC is not a server-enforced approval boundary.

### Live input-request state

Clients can opt into `ObserveInputRequests` on `AttachConversation`. The agent
sends a snapshot of open requests for that conversation before turn replay,
then ordered changes. This state is independent of the turn cursor and is not
stored in SQLite. Reconnecting to the same agent recovers its current snapshot;
a fresh agent starts with no open requests even when the transcript is resumed.

Use the model-only `ask_user` tool with `question` when you need an answer,
not for an optional offer. It posts once in the owning main chat, identifies
its originating task when asked by a linked child, and returns a request ID
without waiting. Don't repeat the posted question in assistant prose. Continue
any independent work; task completion does not close the request.

The current main assistant sees open prose requests and their IDs. To close a
request that was open at the start of the turn, call `resolve_user_input` with
its `request_id` and a nonempty `reply_quote` copied verbatim from the current
human message that answers it. For a question that is no longer needed, call
`withdraw_user_input` with its `request_id`; withdrawal does not mean the user
answered. A linked child can ask but cannot close a request. Ordinary assistant
text doesn't create requests, and unrelated human messages don't close them.

Tool approvals still use the separate permission protocol above. An attachment
can receive a still-live approval, but a cancelled waiter or one lost on agent
restart cannot be answered. Text replies to prose questions do not grant tool
permission.

## Detailed design docs

- `docs/features/cli/native-tool-calling/design.md` — the brainstorm + spec for native tool calling
- `docs/features/cli/native-tool-calling/tasks.md` — the implementation plan
- `docs/features/cli/native-tool-calling/followups.md` — V1 follow-ups (resolved and deferred)
- `docs/features/cli/README.md` — the CLI track spec
- `docs/archive/dispatch.md` — superseded raw-dispatch design (kept for context)

## Known limitations

- **Direct tool invocation:** `/tool` uses CLI-local confirmation, not the model-driven permission protocol; `/bypass` is not required. Use `y` to approve local MCP calls: the current local `[a]lways` callback neither invokes the tool nor persists an allowlist rule (persistence is wired only for stream-origin calls).
- **Tool-call display:** entries can be folded or expanded in tool navigation (Enter/Tab toggles the focused entry). Resumed transcript text is restored, but empty-content tool turns are skipped by the main transcript renderer; this is not a replay of every live tool card.
- **Image attachment storage:** `inspect_image` uses private temporary files under the operating system's temporary directory (Go `os.TempDir()`, not a hard-coded Unix or Windows path). The store retains only metadata and reads image bytes on demand; it has no cumulative per-conversation image-count or byte cap. `Store.Clear` removes a conversation’s files; server shutdown and worker-turn completion close their owned stores. Missing/unreadable files produce lookup misses, and failed writes produce an omitted-image placeholder. Reattaching identical bytes restores a missing file under the same live ID.
- **Image lifetime:** attachment IDs are indexed in memory and do not survive agent restarts. Temporary storage is not durable history: OS cleanup can remove files, and crashes may leave orphan files for OS cleanup. Payloads still occupy memory while being ingested or inspected; this change removes long-lived payload retention in the attachment store, not provider/request limits or other copies elsewhere in the message pipeline.

### Subscription authentication recovery

Expired Claude or ChatGPT subscription login pauses the affected request before either cloud-provider failover or cloud/local fallback. Authentication is a structured failure with a named profile, not a string matched from a routing notice. Ordinary transient failures retain their retry policy; API-key rejection and permission denial do not open subscription login.

The configuration service owns one shared credential service for host providers, workers, refresh, and interactive login. Refresh writes are generation-checked, login attempts are single-use, and reauthentication preserves routing settings and active selection while updating saved account identity. A successful login wakes current requests waiting on that provider/profile; canceled requests stay canceled.

Interactive clients explicitly opt into the authentication gate. `ReauthenticateCloud` refreshes credentials and saved account identity without changing routing, while `ResolveAuthentication` handles explicit fallback or cancellation. These are distinct from onboarding and tool permission approval. Older servers/workers fail closed when they do not support recovery; subscription workers must be upgraded with the host.

Explicit fallback is authorized only for the owning user turn. It switches at an inference boundary, without replaying completed tools, and does not change default routing. If response events have already escaped, the agent does not silently replay them: login repairs credentials, then the interrupted response requires an explicit fresh request.

See the [audit specification](../../efforts/cloud-auth-failover-audit/spec.md) and [verification map](../../efforts/cloud-auth-failover-audit/verification.md) for invariants, compatibility behavior, and tests.

## Conversation-scoped main-chat model selection

The native `session_model` capability and `SessionModel` RPC inspect, set, and
clear a durable main-chat override. A runner receives an immutable per-turn
profile/model snapshot, builds a single account provider without its backup
chain, and disables cross-tier fallback. Workers proxy changes to the host's
conversation store and receive the selected profile on the next turn. Global
task routing and delegated/background work are unaffected. See
[session model overrides](../features/cli/session-model.md).
