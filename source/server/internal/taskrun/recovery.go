package taskrun

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// RecoverBudgetPauses is trusted host startup integration, scoped to a currently
// admitted native parent. It only installs review waiters; execution is impossible
// until the durable single-use claim in Decide. No old context or callback survives.
func (m *Manager) RecoverBudgetPauses(ctx context.Context, parent string) error {
	m.mu.Lock()
	enabled, eligible := m.extensions, m.budgetEligible
	m.mu.Unlock()
	if !enabled || eligible == nil || !eligible(ctx, parent) {
		return nil
	}
	var identity broker.Owner
	var owner *conversation.Ownership
	var err error
	if m.admission != nil {
		owner, err = m.ownership(ctx, parent)
		if err != nil {
			return err
		}
		if owner == nil || owner.ConversationID() != parent {
			return errors.New("recovery ownership mismatch")
		}
		ctx = conversation.WithOwnership(ctx, owner)
		identity = broker.Owner{Conversation: parent, Host: owner.HostInstance(), Epoch: owner.Epoch()}
	}
	recoveryStore, ok := m.store.(interface {
		ListSafePausedTasks(context.Context, string) ([]conversation.TaskRecord, error)
	})
	if !ok {
		return errors.New("safe pause recovery listing unavailable")
	}
	tasks, err := recoveryStore.ListSafePausedTasks(ctx, parent)
	if err != nil {
		return err
	}
	var failures []error
	for _, t := range tasks {
		if t.Status != "safe_paused" {
			continue
		}
		raw, err := m.store.(conversation.SafePauseStore).LoadSafePause(ctx, parent, t.ID)
		var p SafePause
		if err == nil {
			p, err = DecodeSafePause(raw)
		}
		if err == nil && (p.Execution == nil || p.Ledger.Pending == nil) {
			err = errors.New("missing trusted execution descriptor or pending review")
		}
		if err == nil {
			err = p.Execution.Validate()
		}
		if err == nil {
			d := p.Execution
			if d.TaskID != t.ID || d.ParentID != parent || d.ChildID != t.ChildID || d.Task != t.Task || d.WorkDir != t.WorkDir || int64(d.Iterations) != p.Ledger.Original.Iterations || originalTokens(d.Tokens) != p.Ledger.Original.Tokens {
				err = errors.New("execution identity or original allowance mismatch")
			}
		}
		if err == nil {
			_, err = agent.DecodeLoopCheckpoint(p.Checkpoint)
		}
		if err != nil {
			failures = append(failures, fmt.Errorf("task %s resume unavailable; safe pause and partial evidence retained: %w", t.ID, err))
			continue
		}
		var ticket *broker.WorkTicket
		if m.admission != nil {
			ticket, err = m.admission.AdmitWork(identity, broker.TaskAcceptanceWork)
			if err != nil {
				return err
			}
		}
		m.mu.Lock()
		if m.closed.Load() || m.cutoverLocked(parent, identity) || m.active[t.ID] != nil {
			m.mu.Unlock()
			if ticket != nil {
				_ = ticket.Complete()
			}
			continue
		}
		// Re-read under the same lock used by Stop and Decide. A stale listing must
		// never resurrect a stopped or already-claimed task.
		current, readErr := m.store.GetTask(ctx, parent, t.ID)
		if readErr != nil || current.Status != "safe_paused" {
			m.mu.Unlock()
			if ticket != nil {
				_ = ticket.Complete()
			}
			continue
		}
		child, cancel := context.WithCancel(context.WithoutCancel(ctx))
		stopHost := context.AfterFunc(m.ctx, cancel)
		w := &extensionWait{ledger: p.Ledger, expected: raw, recoveredPause: raw, ready: make(chan extensionDecision, 1)}
		e := &execution{parent: parent, owner: identity, ticket: ticket, cancel: cancel, done: make(chan struct{}), extension: w}
		if err := m.reserveCompletion(e, t.ID); err != nil {
			m.mu.Unlock()
			stopHost()
			cancel()
			e.finishOperation(err)
			return err
		}
		m.active[t.ID] = e
		if m.childParents == nil {
			m.childParents = make(map[string]string)
		}
		m.childParents[t.ChildID] = parent
		m.wg.Add(1)
		m.mu.Unlock()
		go func(t conversation.TaskRecord, p SafePause, e *execution, w *extensionWait) {
			defer m.wg.Done()
			defer stopHost()
			defer cancel()
			var result dispatch.Result
			_ = json.Unmarshal(t.ResultJSON, &result)
			select {
			case <-child.Done():
				m.finish(child, t, e, result, child.Err())
			case decision := <-w.ready:
				if decision.err != nil {
					m.finish(child, t, e, result, decision.err)
					return
				}
				spec := p.Execution.Spec()
				spec.Restart = &dispatch.RestartContinuation{Descriptor: *p.Execution, Checkpoint: p.Checkpoint, Iterations: decision.continuation.Iterations, Tokens: decision.continuation.Tokens}
				spec.BudgetPause = m.continuingPauseHandler(t, e, &w.ledger, w.expected)
				m.run(child, t, spec, e)
			}
		}(t, p, e, w)
	}
	return errors.Join(failures...)
}

// Dispatch represents unlimited tokens as zero; the ledger uses -1.
func originalTokens(tokens int) int64 {
	if tokens == 0 {
		return -1
	}
	return int64(tokens)
}
