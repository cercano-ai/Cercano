package agent

import (
	"context"

	"cercano/source/server/internal/conversation"
)

// OwnedScheduling is opt-in, installed before a prepared agent is exposed.
// Callbacks must derive authority from the incoming capability, never an ID lookup.
// The scheduling callbacks admit the exact owner before creating any timer.
type OwnedScheduling struct {
	ReportFailure func(context.Context, error)
	Recap         func(context.Context, string) error
	Compaction    func(context.Context, string) error
}

func WithOwnedScheduling(s *OwnedScheduling) AgentOption {
	return func(a *Agent) { a.ownedScheduling = s }
}
func (a *Agent) HasOwnedScheduling() bool { return a.ownedScheduling != nil }
func (a *Agent) ScheduleRecapContext(ctx context.Context, id string) error {
	if s := a.ownedScheduling; s != nil {
		return conversation.ForegroundRequired(ctx, func() error { return s.Recap(ctx, id) })
	}
	a.ScheduleRecap(id)
	return nil
}
func (a *Agent) ScheduleCompactionContext(ctx context.Context, id string) error {
	if s := a.ownedScheduling; s != nil {
		return conversation.ForegroundRequired(ctx, func() error { return s.Compaction(ctx, id) })
	}
	a.ScheduleCompaction(id)
	return nil
}

// SchedulePersistedAssistant is deliberately a legacy no-op: legacy persistence
// callers already schedule after their turn and must not acquire new behavior.
func (a *Agent) SchedulePersistedAssistant(ctx context.Context, id string, replyCommitted bool) error {
	if !a.HasOwnedScheduling() {
		return nil
	}
	// Only this post-append handoff may be settled by definite non-admission.
	// Classify inside the handoff, before a failure can be recorded. Compaction
	// remains a separate required handoff even when recap was not admitted.
	if err := conversation.ForegroundRequired(ctx, func() error {
		err := a.ownedScheduling.Recap(ctx, id)
		if replyCommitted && conversation.IsRecapAdmissionRefusal(err) {
			return nil // No accepted job to join and no retry obligation.
		}
		return err
	}); err != nil {
		return err
	}
	return a.ScheduleCompactionContext(ctx, id)
}

func (a *Agent) reportOwnedFailure(ctx context.Context, err error) bool {
	if err == nil || a.ownedScheduling == nil {
		return false
	}
	if a.ownedScheduling.ReportFailure != nil {
		a.ownedScheduling.ReportFailure(ctx, err)
	}
	return true
}
