# Desktop client boundaries

Target design, not a statement of implementation. Paths below are relative to source. See acceptance.md for evidence.

## Session

Generate the client from proto/agent.proto. Inject one connection owner per selected endpoint, not per view. Follow server/pkg/agentclient/client.go Dial vs DialExisting and clients/cli/main.go: discover and optionally launch for default local selection only. Explicit addresses (even loopback) attach only. Carry the negotiated identity, pinned endpoint authentication and version/capability checks before loading state. Do not silently fall back to another agent or weaken authentication on failure. On reconnect invalidate old callbacks by session generation and refresh subscriptions and metadata. Retry reads, never automatically replay a send, approval or settings write with an unknown outcome. As in clients/cli/internal/ui/session_close.go, deliberate pinned quit releases the attachment; transport loss is not release. Neither means cancel owned tasks, restart nor shut down. Respect pinned restrictions and require confirmed shutdown before replacement.

In agentclient.connectIntent the send and receive limits are 64 MiB. DialExisting uses a 600 ms connection deadline and redials only the selected endpoint. The base transport is plaintext, not a secure remote tunnel. Preserve the existing trusted transport boundary. Pinned metadata and authentication are additional dial options. Credential isolation requires a single transport and a positive GetCredentialPolicy response with credentials disabled; fail closed on error.

## Turn and view lifetimes

server/internal/server/server.go StreamProcessRequest binds the initiating turn to stream context, uses beginTurn and a lossless broker subscriber with delivery barrier. A superseding turn can cancel the previous generation and fence writes. Serialize sends per conversation. Keep the owning call outside the selected view. Stop cancels that call, not the channel; loss of that stream can terminate execution, including its autonomous chain. Refresh persisted state after interruption. Do not infer success from end of stream alone.

AttachConversation observes via ReplayPage after (epoch, generation, sequence). Apply ordered events once, advancing only after application. Keep opt-in scoped prompt snapshots independent of that cursor. On gaps reconcile against persisted turns rather than concatenating a second transcript. On revocation stop observation and show disconnection. Never enable sending, permission responses or input answers for observers. Only the initiating session can respond to current scoped requests; clear stale requests and never infer permission from a notification. Deny and allow use the corresponding tool call RPCs, not text messages.

server/internal/server/task_subscription.go and server/internal/taskrun/manager.go separate parent-scoped snapshots/progress from host execution. Maintain a separate task cursor. Tab selection, dismissal, view disposal and subscription cancellation must not stop a child. Refresh on feed loss, expose interrupted state, never resubmit. DismissSubAgent/ReopenSubAgent are visibility controls. A stop tool is not a public cancellation RPC.

## Data and rendering

Agent owns history, execution, routing and configuration. List metadata; resume with StreamResumeConversationViewportFirst (tail, hydration, backfill), not a second send. server/internal/runner/core.go persists agent.UserMessage before inference. agent/user_blocks.go interleaves [image N] markers. hostsvc/persistence/persistence.go maps stored blocks JSON to PersistedTurn.ContentJson. Decode ordered blocks with byte and pixel bounds; temporary visionattach IDs and ExportImage are not restart storage. Never open server paths as local files.

Keep view models per endpoint and conversation with draft blocks, selection, scroll anchor, follow state and selected preview. Bind virtualized rows by stable identity. Batch deltas on the UI dispatcher, mutate only active blocks, freeze completed rows and preserve the anchor on prepend. Dispose decoded images on eviction. Inject clipboard, picker and preview handlers; keep fixtures in a separate harness. Use compiled bindings and shared theme resources.

Device preferences include pins and explicit opens per agent, theme and send gesture. No duplicate agent database. Read agent settings, patch dirty fields only, read back and show restart requirements. Never bind stored keys. Gate additive fields on support; surface unavailable operations on older agents. No independent desktop control listener.
