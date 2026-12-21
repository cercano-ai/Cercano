package taskrun

import (
	"cercano/source/server/internal/broker"
	"context"
)

// RequestOwnedStop only signals a live execution. It never recovers a paused
// task or writes a terminal status. Completion remains the executor's job.
func (m *Manager) RequestOwnedStop(ctx context.Context, owner broker.Owner, terminal, id, child string) (bool, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	e := m.active[id]
	if m.admission == nil || m.closed.Load() || m.cutoverLocked(owner.Conversation, owner) || e == nil || e.owner != owner || e.parent != owner.Conversation || e.stop || e.budgetFenced || e.cancel == nil {
		return false, nil
	}
	t, err := m.store.GetTask(ctx, owner.Conversation, id)
	if err != nil {
		return false, err
	}
	if t.Status != "running" || t.ChildID != child || t.ParentID != owner.Conversation || t.ID != id {
		return false, nil
	}
	if err := ctx.Err(); err != nil {
		return false, err
	}
	// Linearize acceptance at the terminal check while task state is locked.
	if err := m.admission.ValidateTerminal(owner, terminal); err != nil {
		return false, err
	}
	e.stop = true
	e.cancel()
	return true, nil
}
