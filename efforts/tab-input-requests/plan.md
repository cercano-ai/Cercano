# Pulse the main chat tab for open input requests

Implement the behavior in spec.md. Keep the main chat as the only interaction surface. A request can remain open while work continues.

## Track requests and expose current state

Objective: give attached clients the same authoritative view of actionable requests, including after reconnect. Files: an agent-memory-only request registry, source/proto/agent.proto, generated bindings, and related server handlers. Tests: fresh-process empty state, replay boundaries, scope isolation, and duplicate updates.

- [~] Define a request ID, owning main conversation, source task or prompt, visible question, and lifecycle state. Keep prose requests only in agent memory and associate each with one visible main-chat entry; make retries idempotent.
- [x] Expose a scoped snapshot of open requests followed by ordered changes without a snapshot-to-subscription gap. Regenerate bindings with the project workflow. Reject stale or foreign updates; test reconnect during a state change and concurrent clients.

## Connect the sources of input requests

Objective: publish questions when asked, not when a turn ends. Files: source/server/internal/agent/{toolloop.go,pending.go}, tool registration and model instructions, and source/server/internal/server prompt and task handlers. Tests: nonblocking questions, child attribution, selective resolution, and approval validity.

- [ ] Add a nonblocking ask_user operation. Route the question to the owning main chat, including its task of origin, exactly once. Return to the caller so independent work can proceed. Make the open questions and their IDs available to the main assistant across turns.
- [ ] Provide scoped operations to resolve a prose request from a relevant human reply or withdraw it when obsolete. Do not treat host messages, focus, task retirement, or the next arbitrary reply as answers. Test two simultaneous questions and an unrelated reply.
- [ ] Inventory actionable decision and permission prompts; connect their actual registration, response, cancellation, and expiry paths to request state. Present and answer them in the main chat through existing permission checks. Verify that reconnect to a live waiter works and that restarting the server never resurrects a dead waiter. Prose resolution must not approve tools.

## Render the pulse in the terminal

Objective: make unanswered requests visible without changing task tabs or their status markers. Files: source/clients/cli/internal/ui/{conversation_attachment.go,chat_tabs.go,tab_strip.go} and related update and timer handling. Tests: conversation attachment, tab animation, tab hit regions, and task retirement.

- [~] Track the open request IDs for the attached main conversation. Replace state on a fresh snapshot, ignore stale subscription generations, and clear local state when switching conversations. Show the question and source in the main chat even when another tab has focus.
- [~] Gently vary the whole main tab background while it is unfocused and has open requests. Keep text readable, tab width and hit regions stable, and the existing error marker and working spinner intact. Stop unnecessary animation ticks when the tab is focused or no request remains; never switch focus to deliver a question.
- [ ] Test focus and blur, multiple requests, concurrent error or working status, and child-tab retirement without request loss. Use controlled ticks rather than timing-sensitive sleeps.

## Verify the full interaction

Objective: verify the new server-to-terminal contract and document how models and clients use it. Files: server/client integration tests, docs/agent/README.md, and docs/features/cli/README.md. Tests: focused package tests, boundary integration tests, and a terminal visual check.

- [ ] Drive the acceptance example across the server/client boundary: child asks and keeps working, second request opens, child finishes, unrelated input arrives, user answers one question, client reconnects, final answer from a second client clears the pulse everywhere. Check that the question appears once and only the main chat accepts interaction.
- [ ] Test server restart separately with both an in-memory prose question and an invalidated approval. Run relevant server and CLI suites and race checks for subscription and response paths.
- [ ] Check the pulse in a real terminal for contrast, steady label width, and focus behavior. Document when to ask explicitly, how to close a specific request, and why outstanding questions do not imply stopped work.
