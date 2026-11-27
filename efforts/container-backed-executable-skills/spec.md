# Container-backed executable skills

## Problem and motivation

Cercano needs isolated workspace execution before development tasks can safely run on a persistent host. Repository code, dependency installers, generated commands, and delegated tasks must not execute directly in the host environment or inherit its credentials and filesystem authority. Local development on macOS is a baseline requirement, not a later alternative to persistent Linux hosting.

Skills should do more than describe manual command sequences. Repeatable operations belong in tested functions and packaged scripts with structured inputs, outputs, and predictable failures. The model supplies intent and judgment; deterministic code performs provisioning, execution, result collection, and cleanup.

## Goals

Provide Linux-container workspaces on macOS through a supported local container runtime and on Linux hosts. Provide trusted in-process host functions for container lifecycle and policy enforcement. Let executable skills invoke constrained lifecycle operations and run packaged implementations inside their assigned workspace. Route all workspace tools and delegated workspace work consistently to that environment.

Persistent-server workspace execution must fail closed when its container cannot be established or reached. Success means a user can create an isolated project workspace, run a packaged development action, inspect changes and test evidence, and retain or discard the environment without accidental loss of unreviewed work or mutation of the original checkout.

## Non-goals

This effort does not introduce a separate privileged broker, native macOS application isolation, Windows host acceptance, production deployment orchestration, or a general multi-tenant hostile-code sandbox. It does not promise protection if the Cercano host application itself is compromised. It does not require supporting every container runtime or automatically installing a runtime. Existing non-container local workflows are not universally removed.

## Architecture and responsibilities

The agent invokes named operations with structured arguments. The host validates the caller, input, workspace binding, and permissions before running trusted lifecycle functions. These functions own environment creation, inspection, stopping, retention, destruction, and recovery. They accept constrained requests rather than arbitrary privileged runtime options or model-composed lifecycle shell commands.

Workspace actions execute packaged scripts or executables inside the assigned container. Skill instructions explain when to invoke actions and how to interpret results; packaged implementations perform the repeatable work. Input and output contracts, implementation identity, execution location, time bounds, and permission requirements must be explicit and validated. Capability declarations request authority; they do not grant it. A repository-provided skill cannot declare itself trusted host code or acquire container-management access.

A workspace identity binds execution to its owner, task, machine, isolated environment, filesystem root, and policy. Tool locus chooses the machine; workspace isolation chooses the execution environment on that machine. File reads, edits, searches, commands, skill actions, and delegated tasks must honor the same binding. Host orchestration and user-facing integration operations remain distinct from workspace execution.

Results include status, exit information where applicable, bounded logs, structured action output, and artifact references. Invalid output, interruption, and partial completion must be visible rather than reported as success. Packaged arguments are passed as data rather than interpolated into generated shell commands.

## Security and compatibility constraints

Persistent-server mode must not silently fall back from container execution to host execution. Permission bypass settings cannot disable this deployment boundary. Missing runtime, stale workspace binding, unavailable container, and unsupported execution paths must produce explicit errors.

Workspace code cannot receive container-runtime sockets, privileged container access, host process namespaces, unrestricted host mounts, or implicit host credentials. Host functions enforce resource limits and explicit filesystem, network, credential, and port-access policy. Network policy must account for access to the host, private services, and infrastructure metadata endpoints, not just the public internet. Repository build instructions and dependency installation are workspace code too.

The original checkout must not become writable container storage implicitly. Workspace import and result export must be deliberate, with path traversal, symlink, and untrusted archive handling covered. An artifact or diff must not itself authorize arbitrary writes to the host.

Ordinary containers are the isolation baseline, not a claim of protection against every kernel vulnerability or mutually hostile tenants. The supported deployment threat model and residual risks must be documented. Mac runtime virtualization is expected; native Linux execution on macOS is not required.

Existing instruction-only skills remain usable. Executable support must distinguish trusted lifecycle operations from workspace scripts without treating all skill packages as privileged extensions. Exact manifest syntax and runtime integration must be grounded in the existing consumers before implementation; this spec does not assert a schema already exists.

## Lifecycle and durability

Workspace ownership and lifecycle must survive host restart independently of model memory or conversation completion. Creation and deletion record enough intent to reconcile interrupted operations. Cleanup identifies owned resources rather than acting on broad name patterns. Unknown or mismatched resources are surfaced instead of blindly adopted or deleted.

Container lifetime and work retention are separate. Cleanup cannot silently remove the only copy of unreviewed work. Cancellation, timeout, restart, and failed provisioning must leave inspectable outcomes. Safe lifecycle retries must not imply automatic retries of arbitrary scripts with potentially irreversible effects.

## Decisions

### Container management lives in the host

Chosen approach: trusted in-process functions, not a separate broker. The user explicitly rejected a broker as unnecessary for the current scope. The objective is to isolate workspace code; surviving compromise of the host application is outside the requirement.

| Axis | In-process host functions — chosen | Separate workspace broker — deferred |
|---|---|---|
| Complexity | Lifecycle service and runtime integration in the existing host | Same functionality plus a process, authenticated protocol, supervision, and compatibility handling |
| Risk | Host retains runtime authority; host compromise is outside the threat model | Can separate authority if operating-system permissions actually prevent bypass; protocol and broker flaws remain |
| Outcome | Meets the agreed workspace-isolation requirement | Adds a host-compromise boundary not required now |
| Operational effects | Existing host packaging and service lifecycle | Additional installation, identity, upgrade, and recovery concerns |

### Local macOS support is a baseline

Chosen scope: Linux containers on macOS and Linux hosts. Restricting the first version to Linux hosts would exclude the active development environment and was rejected. Native macOS application isolation is a different problem and is excluded. No additional platform-choice gate is required.

### Skills include deterministic implementations

Chosen approach: executable capabilities backed by tested functions and packaged scripts, not instructions that make the model repeatedly construct lifecycle command sequences. Lifecycle authority remains in trusted host functions; ordinary skill implementation executes inside its workspace. Skill metadata cannot elevate its own authority.

### Isolation is enforced across workspace tools

Chosen approach: consistent workspace binding and fail-closed persistent-server execution. Containerizing only skill scripts while letting ordinary workspace tools operate on the host would fail the agreed safety requirement and is not a viable alternative.

## Current implementation evidence and limits

A bounded delegated inspection reported that source/server/internal/skills/skills.go represents skills as names, descriptions, and canonical Markdown, loads embedded SKILL.md files, and renders generated skill trees (lines 24–111). It did not establish an executable-skill runtime. The inspected toolstack exposes dependency wiring through CapDeps and InstallCapabilities in source/server/internal/toolstack/toolstack.go (lines 67–177). These are candidate integration seams, not verified container routing interfaces.

The skills consumer package, complete tool-locus implementation, persistence schema, and permission enforcement paths were not established by that inspection. The execution plan must identify their concrete integration points through bounded reconnaissance before prescribing edits. Neither the failed earlier broad audit nor this limited trace is evidence that workspace routing is absent elsewhere.

## Acceptance criteria

A supported Mac host and a Linux host can create Linux-container workspaces and run a packaged development action without manual model-generated lifecycle commands. A representative application can build, run tests, and expose an explicitly permitted development endpoint accessible to the user.

Workspace file operations, commands, skill actions, and delegated work resolve to the same isolated filesystem. A container-side marker and host-side sentinel demonstrate correct execution location and absence of unintended host mutation. Attempts to escape through paths, mounts, runtime sockets, privilege requests, inherited credentials, or host fallback are rejected or constrained by documented policy.

Structured action input and output validation, timeout, cancellation, malformed results, and bounded log handling have automated coverage. Existing instruction-only skill behavior has regression coverage.

Missing runtime, container loss, partial creation, host restart, and interrupted deletion produce explicit recoverable states. Reconciliation does not delete unrelated resources. Cleanup preserves work according to explicit retention decisions. Result export handles untrusted paths safely.

Integration acceptance includes real runtime execution on macOS and Linux, not only mocked adapter tests. Security-sensitive invariants receive negative tests. Documentation explains runtime prerequisites, the supported threat model, access policy, recovery, and retention behavior.

## Review status

The user approved this specification on 2026-11-27 and authorized implementation planning. Implementation remains subject to approval of the completed plan; no code changes are authorized by spec approval alone. Remaining concrete integration details and policy defaults must be made explicit during plan preparation; any consequential new security or architecture fork must be surfaced rather than silently chosen.
