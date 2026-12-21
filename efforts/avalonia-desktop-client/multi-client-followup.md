# Shared client and profile review — deferred

Scope revision, 2026-12-21: match current terminal behavior through existing agent interfaces. Record shared issues here instead of adding desktop-only policy, extending agent authorization or pausing parity work. Review these together with the new profile system. This does not remove existing safeguards or undo prior work.

- Authentication: `authentication_gate.go` matches the pending request for fallback/cancel. Review stale decisions after terminal takeover and whether profile-wide credential refresh should resume all matching paused chats. Check the destination shown before fallback against changed profile mappings.
- Conversation lifecycle: review conflicting sends, takeover, observer access, recovery after uncertain delivery, and deletion while turns or delegated work are active. Permanent deletion remains deferred.
- Settings: reconcile profile replacement/removal by name, concurrent active-account changes, routing and tier edits, and agent-wide permission changes. Read-back alone cannot exclude concurrent writes.
- Review existing guarded desktop paths alongside terminal equivalents (tool decisions, model changes, child stop, MCP registrations and routing). Decide shared behavior centrally, including compatibility with older clients. Do not introduce parallel profile storage.
