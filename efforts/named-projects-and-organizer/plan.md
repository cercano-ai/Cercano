# Named projects and conversation organizer

Use the approved spec as the acceptance criteria. Implement manual filing and Undo before enabling model suggestions. Use isolated stores, fake providers and synthetic chats. Do not test against personal history or live accounts.

Separate follow-ups after planning, not organizer tasks: reproduce the inactive “named projects and organizer specification” link in the Info question callout and check mouse and keyboard activation against normal transcript preview. Finish dialog theme inheritance, six-theme button checks, stronger red Stop and a visible neutral Deny outline (at least 3:1 against adjacent background).

## Phase 1 — Project identity and reversible changes

Objective: preserve directory data and establish one authoritative record of each project action. Files: source/server/internal/conversation/store.go, adjacent migrations, new project store and tests. Tests: existing store upgrade, reopen, concurrent writers, rollback, Undo sequence.

- [x] Seed an old store with terminal chats, shared directories, worktrees, pinned and archived chats. Verify the upgrade leaves them unfiled and preserves all existing data.
- [x] Add stable project IDs, names, optional default directories and unique membership per chat. Keep empty projects. Do not repurpose directory fields.
- [ ] Implement validated create, rename, default directory edit, delete, single move, unfile and batch changes. Delete only the project and its memberships. Treat an approved batch as one transaction.
- [ ] Store action identity, actor scope, before and after state, conflict checks and retry results atomically with the change. Do not store model prompts or recaps in the history. Failed and no-op requests add no step.
- [ ] Undo the most recent project action only. Validate all affected records before reversing any. Preserve unrelated writes; reject unsafe reversals without consuming the action. Track restored state so undoing later moves does not invalidate their predecessor.
- [ ] Test 30 filed chats followed by two manual moves: Undo B, Undo A, then Undo all 30 and only safe batch-created projects. Include rename, deletion, new external members, competing writers, repeated requests, injected failure and reopen.

## Phase 2 — Agent and client contract

Objective: expose organization without taking control of chats. Files: source/proto/agent.proto, source/server/pkg/proto, source/server/internal/server, source/server/pkg/agentclient, source/clients/desktop project session adapter and desktop.tests. Tests: temporary Go agent and desktop client, including version mismatch.

- [ ] Add compatible project listing, membership, new-chat destination, revision, mutation and labeled Undo contracts. Regenerate bindings with repository tooling. Scope reads and writes to the authorized store and reject unauthorized requests.
- [ ] Return empty projects independently of paged chat history. Refresh membership and counts after changes from another client. Keep older clients' directory fields intact; fall back to existing navigation on unsupported agents without pretending changes saved.
- [ ] Verify ownership, active streams, drafts, queued messages and working paths are unchanged by filing. Test lost responses and retries using the same action identity.

## Phase 3 — Manual sidebar organization

Objective: make filing useful without a model. Files: source/clients/desktop/Sidebar.cs, ChatNavigation.cs, MainWindow.axaml, window handlers, new project controls, desktop.tests and desktop.windowtests. Tests: keyboard and pointer interaction, refresh, restart, running chats.

- [ ] Render Projects, Unfiled, pins and archive using stable membership. Keep search, background attention, pin and archive behavior. Store explicit expansion per agent and project ID; new groups start closed. Preserve choice through rename.
- [ ] Add accessible create, rename, delete and default directory controls. State that deletion unfiles chats. Provide drag and drop and Move to project, including Unfiled, without restoring the old overflow button.
- [ ] Create chats inside a project with an optional overridable starting directory. Validate the path through existing checks. Never change the directory of an existing chat or silently choose a different path.
- [ ] Expose labeled project Undo using the shared history. Preserve text editor Undo. Test move during a reply, archive/restore, cross-directory grouping, empty folders and conflicts.

## Phase 4 — Independent routing and private suggestions

Objective: generate proposals only, using the approved metadata and route. Files: source/server/pkg/config, source/server/internal/routingwire, source/server/internal/server, source/clients/cli/internal/ui, source/clients/desktop/RoutingSettings.cs and RoutingSession.cs. Tests: configuration upgrade, both settings clients, captured model requests and invalid responses.

- [ ] Register Project organizer beside Compaction, default Secondary / Light. Copy saved Compaction route overrides once, preserving any explicit organizer choice. Verify edit, reset and restart cannot re-copy overrides. Test global redirects and independence from foreground chat selection.
- [ ] Build a paged eligibility snapshot across all unfiled history, not just visible rows. Exclude archived chats unless requested. Provide bounded titles, folder names, project names, aggregate associations and opaque references. Include saved recaps only when explicitly enabled for that analysis.
- [ ] Use a tool-free model call with bounded input and output. Test that no transcript, full path, file, credential or unrelated chat content is read or sent. Treat labels and recaps as data, not instructions. Keep raw metadata out of diagnostics.
- [ ] Validate proposed destinations, distinct candidate IDs, scope and requested options. Prefer existing projects, consolidate duplicate suggestions across chunks, and leave uncertain cases for review. Test cancellation, timeout, malformed responses, unavailable routing and malicious labels with zero organizational writes.

## Phase 5 — Invitation, review and Apply

Objective: give first-time and returning users the same review workflow. Files: source/clients/desktop/ChatNavigation.cs, Sidebar.cs, MainWindow.axaml, new organizer view and state, desktop.windowtests. Tests: first launch, repeat use, focus, cancellation, edits and stale state.

- [ ] After successful history discovery, offer the invitation once for pre-existing unfiled chats. Persist dismissal locally per agent. Show counts; never start analysis automatically. Keep Organize projects available from Projects and Unfiled for future terminal chats.
- [ ] Build a centered accessible overlay with scope, review and confirmation steps. Use shared buttons, keyboard navigation, visible focus, scrolling and focus restoration. Reset optional recap and archive access for each run.
- [ ] Support existing/new project suggestions, expandable chat lists, rename, merge, individual moves, group exclusion and Needs review. Preserve edits on Back. Preview exact counts and make leaving chats unfiled explicit.
- [ ] On Apply only, submit the reviewed changes as one action. Reject stale proposals with a refresh path, retain review on failure, and prevent double submission. Cancel or switching agents must not apply late results.
- [ ] Verify the full 30 + 1 + 1 Undo sequence through the interface with an isolated agent. Verify a second run suggests existing projects for new terminal chats and excludes manually filed chats.

## Phase 6 — Compatibility and release checks

Objective: verify the combined workflow and document it. Files: docs/features/desktop/README.md, docs/features/desktop/settings.md, desktop help, affected test fixtures. Tests: targeted server, terminal, desktop unit, headless window and cross-client integration suites.

- [ ] Run affected suites and isolated old/new client combinations. Test a large history spanning multiple pages, two simultaneous clients, connection loss and restart. Confirm no silent data loss or execution changes.
- [ ] Check screenshots in light and dark at normal and narrow widths and increased zoom. Exercise drag and drop, keyboard-only review and editor Undo on a native desktop. Record unverified cases separately.
- [ ] Document manual filing, model data boundaries, route settings, invitation, conflict handling and Undo. Record results and remaining limitations; check the scoped diff for unrelated edits and generated artifacts.
