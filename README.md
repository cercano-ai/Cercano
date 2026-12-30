# Cercano

Cercano is a free, open-source AI coding agent and harness with built-in delegation
and configurable cloud and local inference. It has a packaged terminal client
and an Avalonia desktop client in [internal beta](docs/features/desktop/README.md).

**[Visit the Cercano website](https://cercano-ai.github.io/Cercano/)** for the
product overview and links to [installation](https://developer.cercloud.ai/getting-started/install/),
[first-run setup and usage](https://developer.cercloud.ai/getting-started/first-run/),
and user documentation. This README focuses on development and planning.

## Installation

Public versions as of 2026-11-27:

| Channel | Cercano version |
| --- | --- |
| Linux apt (amd64 and arm64) | 0.28.2 |
| macOS Homebrew | 0.27.0 |
| Windows Chocolatey | 0.27.0 (package version 0.27.1) |
| Latest [GitHub release](https://github.com/cercano-ai/Cercano/releases/latest) | 0.27.0 |

- **macOS** - Requires Apple Silicon and macOS 12 or later. Install with [Homebrew](https://brew.sh/):

  ```bash
  brew install cercano-ai/cercano/cercano-agent cercano-ai/cercano/cercano-cli cercano-ai/cercano/cercano
  ```

- **Windows (x64, experimental, unsigned)** - Install with [Chocolatey](https://chocolatey.org/install) from an elevated PowerShell:

  ```powershell
  choco install cercano -y
  ```

  See the [Windows installation guide](docs/installation-windows.md).
- **Linux (amd64 and arm64, experimental)** - Install from the apt repository using the [Linux apt steps](docs/linux-artifact.md#install-with-apt), which include checking the signing key. arm64 packages have not yet been tested on real arm64 hardware.
- **First run** - Run `cercano-cli` and follow the setup prompts; it starts the local agent automatically.
- **Package details and upgrades** - See the [macOS installation guide](docs/installation-macos.md) for split-package readiness caveats and migration guidance before upgrading an older install.
- **More help** - See the [installation guide](https://developer.cercloud.ai/getting-started/install/) and [first-run guide](https://developer.cercloud.ai/getting-started/first-run/).

## Development

- **[Developer guide](docs/agent/self-dev.md)** - Start here for source builds, tests, isolated development hosts, and exact reconnect guidance.
- **[Agent architecture](docs/agent/README.md)** - Understand the shared agent, configuration, permissions, and client/server responsibilities.
- **[CLI development](docs/features/cli/README.md)** - Find the current terminal interface, implementation status, and outstanding work.
- **[Contributor instructions](AGENTS.md)** - Follow repository-specific guidance when working on Cercano.
- **[Updating model defaults](docs/agent/model-default-updates.md)** - Coordinate IDs, capacity/output budgets, metadata, overrides, and verification.

Build and test both Go modules from the repository root using the
[developer guide](docs/agent/self-dev.md#layout--build). Prefer its Makefile
builds for version metadata and conditional signing; module builds do not launch
an agent. Follow the guide's separate launcher and state-isolation instructions
before running a development host against real conversations.

## Architecture and repository map

The shared Go agent owns execution, model routing, permissions, and conversation
storage. The terminal and desktop clients both connect over gRPC.

- **[Agent server](source/server/)** - Agent, gRPC server, MCP handlers, and shared packages.
- **[Terminal client](source/clients/cli/)** - Bubble Tea terminal UI in a separate Go module.
- **[Desktop client](source/clients/desktop/)** - Avalonia UI in a .NET 10 project; see the [macOS build and `cercano_d` launcher](docs/features/desktop/launch.md).
- **[Inference interfaces](source/server/internal/engine/)** - Pluggable inference and embedding services.
- **[MCP tools](source/server/internal/mcp/)** - Cercano tool handlers; [web pipelines](source/server/internal/web/) handle fetching, search, and research.
- **[Tool skills](source/server/internal/skills/catalog/)** - Canonical skill instructions; see [contributor instructions](AGENTS.md) for generated mirrors and distribution copies.
- **[Website](website/README.md)** - Website development and deployment guidance.
- **[Documentation](docs/)** - Architecture, developer guides, specifications, plans, and research.
- **[Efforts](efforts/)** - Scoped specifications and execution plans, including the roadmap links below.

## Known issues

These are limitations and areas needing real-workflow feedback, not all
confirmed defects. Report reproducible examples rather than assuming roadmap
goals are available features.

- **Supervisory threads** - Real-workflow feedback is welcome, especially reproducible examples of unnecessary challenges or escalation.
- **Task pane** - Report reproducible bookkeeping inconsistencies between the task pane, plans, and conversation.
- **Desktop HTTPS links** - Links open in the system browser today. An embedded Chromium preview is planned but has not shipped. See the [spec](efforts/desktop-embedded-chromium/spec.md) and [plan](efforts/desktop-embedded-chromium/plan.md). Contributors should first verify native Chromium sandbox compatibility with Avalonia 12 on Apple Silicon.
- **Platform validation** - Linux and Windows remain experimental; Windows artifacts are unsigned and native test coverage and real-workflow validation remain incomplete. See the [Linux artifact guide](docs/linux-artifact.md) and [Windows testing checklist](docs/windows-artifact.md); see the [Windows installation guide](docs/installation-windows.md) for package details.
- **Package migration** - Split Homebrew packages do not automatically restart agents, and migration from older monolithic installs needs care. See the [macOS installation guide](docs/installation-macos.md) before upgrading.
- **IDE integration** - ACP v1 stdio is implemented, but editor-specific UI validation remains. Session-history loading, editor-provided MCP servers, and ACP v2 are unsupported; see [ACP limitations](docs/acp.md).
- **MCP transports** - Cercano launches local Model Context Protocol (MCP) servers over standard input/output (stdio) only. Direct local or remote URL connections via Streamable HTTP or legacy HTTP+SSE are not supported.

## Roadmap

These are roadmap goals, not a list of currently available features.

### Host and development environments

- **Persistent server** - A long-running Cercano host in the spirit of dots/*claw,
  bringing integrations and remote access together beyond individual client sessions.
  - **Tool locus — Almost Done** - Select whether workspace tools run on the host
    or a connected client while keeping orchestration on the host. See the
    [execution plan](efforts/client-side-tool-execution/plan.md).
  - **Container skills** - Skills for creating, tearing down, and managing containers
    as isolated development spaces, with security dependent on configuration and
    permissions—not guaranteed by containers alone.

### Personal agent and orchestration

- **Personal Agent — Semi-prototyped** - Early exploration exists as
  [throwaway prototype code](https://github.com/cercano-ai/personal-assistant-old).
- **Orchestration** - Similar in concept to Gas City and other agent orchestration
  systems, with specialized organizational role agents such as a "director of
  engineering" or "executive assistant," tied closely to the personal agent architecture.

### Integrations

- **Computer use — Planned** - Shared desktop control for the CLI and
  Avalonia desktop client. See the [approved spec](efforts/cua-computer-use-integration/spec.md).
- **Remote control** - Remote access and control, including a mobile app.
- **Google apps** - Integration with Google's productivity apps.
- **Microsoft Office 365** - Integration with Microsoft's productivity suite.
- **Slack** - Messaging and workspace integration.
- **Texting** - Explore computer use and/or Twilio as possible integration paths.

## Planning and contributing

- **[CLI track](docs/features/cli/README.md)** - Consult current implementation status and outstanding work alongside the roadmap above.
- **[Routing design](docs/cloud-routing.md)** - Understand task classes, model quality, destinations, and backups before changing execution policy.
- **[Report a problem](https://github.com/cercano-ai/Cercano/issues)** - Include version, platform, route/model, and reproduction steps; redact credentials and private content. Bug reports and pull requests are welcome.
- **[License](LICENSE)** - Cercano is open source under Apache 2.0.
