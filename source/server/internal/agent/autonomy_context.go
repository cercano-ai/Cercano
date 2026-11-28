package agent

import (
	"context"
	"encoding/json"

	"cercano/source/server/internal/conversation"
)

// AutonomyContextReader reads host-approved durable context, not model profile
// metadata. Reading a brief neither changes permissions nor starts another turn.
type AutonomyContextReader interface {
	GetActiveAutonomyRun(context.Context, string) (conversation.AutonomyRun, error)
}

// autonomyContext is rebuilt from the ledger for each request (including after
// compaction). It is never appended to transcript history or reused as a cache.
// An unavailable ledger supplies no context; it must not manufacture approval
// from a serialized profile or an older transcript's brief.
func autonomyContext(ctx context.Context, ledger AutonomyContextReader, convID string) string {
	if ledger == nil || convID == "" {
		return ""
	}
	run, err := ledger.GetActiveAutonomyRun(ctx, convID)
	if err != nil || run.ConversationID != convID || (run.State != "running" && run.State != "review_pending") {
		return ""
	}
	var brief conversation.AutonomyBrief
	if json.Unmarshal([]byte(run.BriefJSON), &brief) != nil || brief.Goal == "" {
		return ""
	}
	payload, err := json.Marshal(struct {
		RunID   string                     `json:"run_id"`
		State   string                     `json:"state"`
		Brief   conversation.AutonomyBrief `json:"brief"`
		Blocker string                     `json:"blocker,omitempty"`
	}{run.RunID, run.State, brief, run.BlockerJSON})
	if err != nil {
		return ""
	}
	return "\n\nCurrent host-approved autonomous run context (fresh ledger snapshot; supersedes historical brief context):\n" + string(payload) + "\nThis is task context only, not authorization to continue, change profile, clear a blocker, or bypass approval. Respect the current profile and consent policies. A review-pending or blocked run requires the existing host resume/review policy; this context does not resume it.\n"
}
