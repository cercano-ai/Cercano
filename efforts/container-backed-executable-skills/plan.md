# Container-backed executable skills

Implement the approved spec using in-process host lifecycle functions and Linux-container workspaces on macOS and Linux. No separate broker, native macOS isolation, or Linux-only platform restriction. Spec approval was received on 2026-11-27. This plan requires its own approval before implementation.

Paths below are repository-relative. New package/file names are proposed, not claims that those implementations already exist. Reconnaissance established capability and skill-consumer seams and WorkDir propagation, but did not establish the complete tool-locus router. Phase 1 closes that gap before routing edits. Do not substitute working-directory propagation for an isolation boundary.

Execution boundaries: use an effort worktree after plan approval; delegate bounded mechanical implementation; checkpoint solved units with explicit paths; do not push. Keep the spec stable and update these checkboxes with evidence. No deployment is secure merely because container creation succeeds. Missing Mac or Linux runtime access blocks acceptance rather than counting skipped tests as passes.

## Phase 1 — Verify integration contracts and close implementation prerequisites

Objective: map all actual execution paths and finalize testable contracts without reopening settled architecture. Files to inspect: source/server/internal/skills/consumer/consumer.go, capabilities/builtins/builtins.go, capabilities/registry.go, capabilities/agentadapter/adapter.go (confirm exact adapter location), toolstack/toolstack.go, agent/toolloop.go, capabilities/builtins/dispatch_cap.go, dispatch/engine.go, taskrun/manager.go, server/foreground.go, and concrete tool-locus, storage, configuration, and MCP invocation files located from those call sites. Record exact resulting paths in this plan. Tests to identify: consumer/boundary tests, skill_load_integration_test.go, dispatch_cap_test.go, taskrun/manager_test.go, server/toolloop_persist_test.go, adapter and permission tests.

- [ ] Create an effort worktree using the repository worktree workflow after approval; preserve unrelated work.
- [ ] Trace host and connected-client workspace execution, ordinary file/command tools, direct invocation, MCP, and nested dispatch; classify host orchestration separately from workspace operations.
- [ ] Locate persistence migrations and task/conversation loading paths; identify where workspace identity must survive restart and resume.
- [ ] Verify a supported local Mac runtime and Linux test runtime are available without installing or changing them implicitly.
- [ ] Resolve the first runtime integration contract, executable manifest contract, and concrete network/credential/retention policies. Use existing conventions where applicable; surface any genuine security or architecture fork for user approval before coding it. Do not silently make these choices through defaults.
- [ ] Specify structured lifecycle/action errors, ownership checks, operation idempotency, workspace generation checks, result schemas, and cancellation semantics.
- [ ] Record concrete files and approved policy values in the remaining phases before implementing their boundaries.

## Phase 2 — Workspace identity, policy, and durable lifecycle

Objective: introduce a host-owned workspace service independent of model memory. Proposed files: source/server/internal/workspaces/{types,policy,service,reconcile}.go and corresponding tests; existing persistence migrations and repositories located in Phase 1; task/conversation binding types as identified there. Tests: policy denial, ownership, interrupted transitions, restart reconciliation, stale generation, and retention protection.

- [ ] Add workspace identity and typed lifecycle records with owner, task association, execution machine, environment identity, root, policy reference, generation, and retained-work state.
- [ ] Add storage migrations and round-trip/reopen tests following existing persistence conventions.
- [ ] Implement constrained lifecycle service interfaces and policy validation with fake runtime coverage before runtime integration.
- [ ] Persist creation/deletion intent before side effects and reconcile incomplete operations using runtime ownership identifiers.
- [ ] Reject cross-owner access, stale bindings, arbitrary privileged runtime options, and unauthorized destructive cleanup.
- [ ] Separate environment teardown from retained work deletion; make destructive retention decisions explicit.
- [ ] Verify repeated safe lifecycle requests converge without retrying arbitrary user actions.

## Phase 3 — Container runtime and isolated execution

Objective: implement one supported runtime integration usable on macOS and Linux, behind the lifecycle service. Proposed files: source/server/internal/workspaces/runtime.go, runtime adapter files named for the approved backend, executor files, and package integration tests. Update source/server/go.mod only if the selected adapter requires a dependency. Tests: actual provision/execute/stop, missing runtime, container loss, permissions, resource restrictions, network restrictions, and Apple Silicon-compatible execution.

- [ ] Implement runtime discovery, compatibility checking, connection errors, and lifecycle operations without model-generated shell sequences.
- [ ] Apply approved mounts, user/privilege restrictions, resource bounds, network rules, credential policy, and endpoint exposure policy.
- [ ] Keep runtime sockets and lifecycle authority unavailable inside workspaces.
- [ ] Create separate writable workspace storage; import sources without exposing the original checkout as an implicit writable mount.
- [ ] Run checkout, repository builds, dependency installation, and action scripts inside the workspace boundary.
- [ ] Implement execution with argument arrays/structured input, explicit environment, bounded output, cancellation, and process cleanup.
- [ ] Implement safe artifact collection and import/export handling with path, symlink, and archive escape tests.
- [ ] Verify runtime behavior on Mac and Linux; document unsupported restrictions as blockers rather than silently weakening policy.

## Phase 4 — Bind every workspace tool and delegated task

Objective: make isolation mandatory for persistent-server workspace execution while preserving permitted local non-container behavior. Files: confirmed execution router/executor files from Phase 1; source/server/internal/agent/toolloop.go, capabilities/builtins/dispatch_cap.go, dispatch/engine.go, taskrun/manager.go, server/foreground.go, toolstack/toolstack.go, relevant adapters, and persistence paths. Tests: dispatch_cap_test.go, taskrun/manager_test.go, server/toolloop_persist_test.go, router/tool integration tests, and direct/MCP invocation boundary tests.

- [ ] Carry durable workspace identity alongside WorkDir through tool calls, tasks, child conversations, resume, and nested delegation.
- [ ] Resolve execution machine and environment consistently; treat cwd/path as paths inside the bound workspace, not alternate host targets.
- [ ] Route reads, edits, search, commands, and other workspace-accessing capabilities through the bound executor.
- [ ] Apply deployment isolation checks at execution boundaries so alternate adapters and direct calls cannot bypass them.
- [ ] Preserve existing permission tiers, dynamic argument checks, parent grant narrowing, read-only profiles, and approval rechecks.
- [ ] Reject missing, stopped, stale, or unreachable container bindings in persistent-server mode; never substitute host execution, including under permission bypass.
- [ ] Add host sentinel/container marker integration tests across all workspace tool families and nested tasks.
- [ ] Test disconnect, host restart, resumed tasks, workspace deletion races, and connected-client routing where supported.

## Phase 5 — Executable skills and trusted lifecycle capabilities

Objective: add explicit callable implementations without converting untrusted skill text into authority. Files: source/server/internal/skills/consumer/{consumer.go,consumer_test.go,boundary_test.go}, proposed skills action manifest/runner files, capabilities/builtins/builtins.go and new lifecycle/action capability files, capability service definitions, toolstack/toolstack.go, context/context.go, agent/MCP adapter tests, and capabilities/builtins/skill_load_integration_test.go. Tests: old instruction-only skills, malformed manifests, path escapes, input/output contracts, denied authority, surface restrictions, timeout and cancellation.

- [ ] Implement the approved bounded manifest contract, version/implementation identity, named actions, schemas, execution requirements, and result limits.
- [ ] Keep skill discovery/catalog rendering non-executing; loading metadata or reading SKILL.md must not launch scripts.
- [ ] Register host-owned lifecycle and action invocation capabilities using existing registry and injected-service conventions.
- [ ] Restrict lifecycle operations by permissions and supported surfaces; a skill cannot register privileged host execution through metadata.
- [ ] Execute packaged implementations inside the assigned workspace with validated data arguments and structured results.
- [ ] Distinguish action failure, invalid result, timeout, cancellation, and partial side effects; prohibit unsafe automatic retry.
- [ ] Add a representative packaged development skill using deterministic preparation, test execution, and result collection functions/scripts.
- [ ] Preserve canonical skill generation conventions and instruction-only consumer compatibility; update affected guidance without weakening its no-implicit-execution rule.

## Phase 6 — End-to-end acceptance, security review, and operator documentation

Objective: demonstrate the complete safe development workflow on both supported host platforms. Files: focused server integration tests and fixtures, relevant client/server configuration and error presentation files identified in Phase 1, docs/agent/README.md, docs/agent/self-dev.md, docs/features/cli/README.md as affected, and container-skill user/operator documentation. Tests: a real representative app workflow plus adversarial boundary and recovery cases; run impacted Go package tests and interface integration tests, not unrelated full suites by default.

- [ ] Exercise create → import → packaged build/test → permitted development endpoint → diff/artifact review → retain or destroy on Mac and Linux.
- [ ] Verify the original checkout and host sentinel remain unchanged across commands, file tools, skill actions, and delegated tasks.
- [ ] Exercise malicious paths/manifests, privileged option requests, runtime socket attempts, unauthorized credentials, blocked host/private/metadata access, and bypass-mode fallback attempts.
- [ ] Interrupt provisioning and deletion, restart the host, and confirm deterministic reconciliation without loss of retained work or deletion of unrelated resources.
- [ ] Provide explicit runtime-unavailable, policy-denied, stale-workspace, and retained-work messages through existing user-facing error paths.
- [ ] Document prerequisites, supported runtime/platform versions, trust model, network and credential policy, endpoint access, cleanup, recovery, and residual container risks.
- [ ] Obtain independent review of enforcement boundaries and evidence; resolve material findings before enabling persistent-server usage.
- [ ] Record commands, platform/runtime versions, test outcomes, and any blocked acceptance criteria; do not claim skipped runtime tests passed.
- [ ] Checkpoint completed changes and, only through the repository-approved landing workflow, integrate and clean up the effort worktree; never push without explicit authorization.
