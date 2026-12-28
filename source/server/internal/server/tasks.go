package server

import (
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/taskrun"
	"context"
	"errors"
)

// serverTasks resolves the startup-owned manager without creating one on calls.
// A missing manager is an integration error, not a synchronous fallback.
type serverTasks struct{ s *Server }

var _ capabilities.Tasks = serverTasks{}

func (x serverTasks) manager() (*taskrun.Manager, error) {
	x.s.taskRunMu.RLock()
	defer x.s.taskRunMu.RUnlock()
	if x.s.taskManager == nil {
		return nil, errors.New("independent task manager unavailable")
	}
	return x.s.taskManager, nil
}
func (x serverTasks) Launch(ctx context.Context, spec dispatch.Spec) (conversation.TaskRecord, error) {
	return x.launch(ctx, spec, false)
}

// A worker can lose the callback response after an attempted mutation. Its
// fence is independent of settlement of the task manager's insertion ticket.
type preparedWorkerTasks struct{ serverTasks }

func (x preparedWorkerTasks) Launch(ctx context.Context, spec dispatch.Spec) (conversation.TaskRecord, error) {
	return x.launch(ctx, spec, true)
}

func (x serverTasks) launch(ctx context.Context, spec dispatch.Spec, workerCallback bool) (conversation.TaskRecord, error) {
	m, err := x.manager()
	if err != nil {
		return conversation.TaskRecord{}, err
	}
	task, accounted, err := m.LaunchWithAccounting(ctx, spec)
	if conversation.IsMutationFailure(err) {
		if accounted && !workerCallback {
			persistsvc.ReportAccountedFailure(ctx, err)
		} else {
			persistsvc.ReportWriteFailure(ctx, err)
		}
	}
	return task, err
}
func (x serverTasks) List(ctx context.Context, parent string, limit int) ([]conversation.TaskRecord, error) {
	m, err := x.manager()
	if err != nil {
		return nil, err
	}
	return m.List(ctx, parent, limit)
}
func (x serverTasks) Inspect(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	m, err := x.manager()
	if err != nil {
		return conversation.TaskRecord{}, err
	}
	return m.Inspect(ctx, parent, id)
}
func (x serverTasks) Wait(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	m, err := x.manager()
	if err != nil {
		return conversation.TaskRecord{}, err
	}
	return m.Wait(ctx, parent, id)
}
func (x serverTasks) PendingBudgetRequestID(parent, id string) string {
	m, err := x.manager()
	if err != nil {
		return ""
	}
	return m.PendingBudgetRequestID(parent, id)
}
func (x serverTasks) Stop(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	m, err := x.manager()
	if err != nil {
		return conversation.TaskRecord{}, err
	}
	return m.Stop(ctx, parent, id)
}

// PendingBudgetReviews exposes only the non-consuming, parent-scoped predicate.
func (x serverTasks) PendingBudgetReviews(parent string) bool {
	m := x.s.budgetReviewManager()
	return m != nil && m.PendingBudgetReviews(parent)
}

// PendingBudgetRequests exposes the non-consuming pending listing for the
// standing budget_decide capability. Unlike PendingBudgetReviews it includes
// requests a wake turn claimed but has not decided, so the tool stays present
// through a wake turn. Empty when reviews are unavailable (worker mode, no
// manager, or nothing pending). Projects the internal review state to the
// capability-facing item type; the raw ledger never reaches model context.
func (x serverTasks) PendingBudgetRequests(parent string) []capabilities.PendingBudgetRequest {
	m := x.s.budgetReviewManager()
	if m == nil {
		return nil
	}
	items := m.PendingBudgetRequests(parent)
	out := make([]capabilities.PendingBudgetRequest, 0, len(items))
	for _, it := range items {
		out = append(out, capabilities.PendingBudgetRequest{
			TaskID:     it.TaskID,
			RequestID:  it.Request.ID,
			Iterations: it.Request.Dimensions.Iterations,
			Tokens:     it.Request.Dimensions.Tokens,
			Evidence:   it.Request.Evidence,
		})
	}
	return out
}

// DecideBudget records one budget decision for the parent's own paused child.
// parent comes from the host's trusted per-chat binding, never from tool
// arguments. Authority is re-resolved, not assumed: in coexistence mode the
// live ownership capability is taken from the host's own registry for that
// conversation and validated again inside the decision path, so a model
// cannot fabricate a parent identity or decide for another chat.
func (x serverTasks) DecideBudget(ctx context.Context, parent, taskID, requestID string, approve bool) error {
	m := x.s.budgetReviewManager()
	if m == nil {
		return errors.New("budget reviews unavailable")
	}
	if x.s.coexistence != nil {
		l := x.s.coexistence
		l.mu.Lock()
		capability := l.owners[parent]
		l.mu.Unlock()
		if capability == nil {
			return errors.New("budget review unavailable: conversation ownership is not live on this host")
		}
		ctx = WithPreparedTaskOwnership(ctx, ownerOf(capability), capability)
	}
	reviewer, err := m.BindBudgetReviewer(parent)
	if err != nil {
		return err
	}
	return reviewer.Decide(ctx, taskID, requestID, approve)
}
