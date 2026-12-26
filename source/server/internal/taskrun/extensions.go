package taskrun

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// Budget review terminal messages are shared by execution and task status presentation.
const (
	BudgetExtensionDeclinedMessage = "budget extension declined; partial work retained"
	BudgetReviewUndecidedMessage   = "budget review ended without a decision; partial work retained"
)

type extensionWait struct {
	// Nil for recovered pauses; live decisions require a viable executor.
	ctx            context.Context
	ledger         BudgetLedger
	expected       json.RawMessage
	recoveredPause json.RawMessage
	ready          chan extensionDecision
	offered        bool
}
type extensionDecision struct {
	continuation dispatch.BudgetContinuation
	err          error
}

// BudgetReviewEligibility is a host-established capability to review a child's
// immediate parent. It must fail closed for unsupported/unknown parents, but
// must not confuse a supported parent's busy turn with lack of capability.
// It runs at launch, outside manager locks; dispatch/model fields cannot supply it.
type BudgetReviewEligibility func(context.Context, string) bool

// EnableBudgetExtensions is trusted host configuration, not a dispatch/model
// option. It must be set before accepting work. Existing dispatch is unchanged
// by default. A nil eligibility capability fails closed (no launch can pause).
// A paused executor retains its live services and scoped grants.
func (m *Manager) EnableBudgetExtensions(eligible BudgetReviewEligibility) error {
	m.mu.Lock()
	defer m.mu.Unlock()
	if len(m.active) != 0 {
		return errors.New("configure extensions before accepting work")
	}
	if _, ok := m.store.(conversation.SafePauseStore); !ok {
		return errors.New("safe pause storage unavailable")
	}
	m.extensions = true
	m.budgetEligible = eligible
	return nil
}

// BudgetReviewer is a host-bound immediate-parent identity. Never expose its
// constructor to model arguments; capability/scheduler hosts bind their current
// authenticated conversation, rather than accepting a conversation ID in a tool.
type BudgetReviewer struct {
	manager *Manager
	parent  string
}

func (m *Manager) BindBudgetReviewer(parent string) (*BudgetReviewer, error) {
	if parent == "" {
		return nil, errors.New("authenticated parent required")
	}
	return &BudgetReviewer{m, parent}, nil
}

// Decide serializes claim, stop and scheduling. No numeric allowance overrides
// are accepted. Claimed work is never automatically retried after a crash.
func (r *BudgetReviewer) Decide(ctx context.Context, id, request string, approve bool) error {
	return r.decide(ctx, id, request, approve, false)
}

// missOffer records a review-turn miss for a still-pending request. A miss is
// a review turn that ended without the model calling budget_decide (model
// finished with prose, or the turn/model failed) — it is not a decision.
// Below maxReviewOffers it only resets the offer flag so a later wake can
// re-offer the batch; no ledger state changes. At the limit the request is
// terminated as review_undecided, exactly as the immediate-decline path did.
func (r *BudgetReviewer) missOffer(ctx context.Context, id, request string) error {
	m := r.manager
	m.mu.Lock()
	e := m.active[id]
	if m.closed.Load() {
		// Mirror the decide-path fence: a closed manager must not be mutated,
		// including in-memory offer state.
		m.mu.Unlock()
		return broker.ErrAdmissionClosed
	}
	if e == nil || e.extension == nil || e.extension.ledger.Pending == nil || e.extension.ledger.Pending.ID != request {
		m.mu.Unlock()
		return ErrBudgetRequest
	}
	m.mu.Unlock()
	attempts := m.incrementOfferAttempts(id)
	if attempts < maxReviewOffers {
		// Reset the offer flag so PendingBudgetReviews turns true again and
		// ClaimBudgetReview can batch this request in a later wake.
		m.mu.Lock()
		if w := e.extension; w != nil && w.ledger.Pending != nil && w.ledger.Pending.ID == request {
			w.offered = false
		}
		m.mu.Unlock()
		return nil
	}
	return r.decide(ctx, id, request, false, true)
}

func (r *BudgetReviewer) decide(ctx context.Context, id, request string, approve, unfinished bool) (decisionErr error) {
	defer func() {
		if decisionErr == nil {
			r.manager.clearOfferAttempts(id)
		}
	}()
	m := r.manager
	// Re-resolve current authority; the retained launch nonce is not authority.
	var identity broker.Owner
	var ticket *broker.WorkTicket
	var reviewScope *broker.OperationScope
	if m.admission != nil {
		owner, err := m.ownership(ctx, r.parent)
		if err != nil {
			return err
		}
		if owner == nil || owner.ConversationID() != r.parent {
			return errors.New("review ownership mismatch")
		}
		identity = broker.Owner{Conversation: owner.ConversationID(), Host: owner.HostInstance(), Epoch: owner.Epoch()}
		ticket, err = m.admission.AdmitWork(identity, broker.PersistenceWork)
		if err != nil {
			return err
		}
		defer func() {
			if reviewScope == nil {
				_ = ticket.Complete()
			} else {
				_ = reviewScope.Finalize(decisionErr)
			}
		}()
		// Opt into evidence only for stores that expose the claim boundary.
		if _, ok := m.store.(claimResults); ok {
			ticket.SetDiagnosticOperation(id)
			reviewScope, err = ticket.OperationScope()
			if err != nil {
				return err
			}
		}
		ctx = conversation.WithOwnership(ctx, owner)
	}
	var store scopedPauseStore
	defer store.deliverDiagnostic() // after mu unlock, including a storage panic
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.closed.Load() || m.cutoverLocked(r.parent, identity) {
		return broker.ErrAdmissionClosed
	}
	e := m.active[id]
	if e == nil {
		if unfinished {
			return ErrBudgetRequest
		}
		return errors.New("resume unavailable: live services and original scoped grants were not rehydrated; recovered safe pause retained")
	}
	if e.parent != r.parent || id == r.parent {
		return errors.New("only the immediate parent may decide")
	}
	if unfinished && e.stop {
		return ErrBudgetRequest
	}
	if e.stop || (m.admission != nil && e.owner != identity) {
		return errors.New("execution stopped or ownership changed")
	}
	if e.budgetFenced {
		return errBudgetUncertain
	}
	w := e.extension
	if w == nil || w.ledger.Pending == nil || w.ledger.Pending.ID != request {
		return ErrBudgetRequest
	}
	if w.ctx != nil && w.ctx.Err() != nil {
		return errors.New("resume unavailable: paused executor canceled; safe pause retained")
	}
	store = scopedPauseStore{SafePauseStore: m.store.(conversation.SafePauseStore), scope: reviewScope, execution: e}
	raw, err := store.LoadSafePause(ctx, r.parent, id)
	if err != nil {
		return err
	}
	if len(w.recoveredPause) > 0 && !bytes.Equal(raw, w.recoveredPause) {
		return errors.New("resume unavailable: recovered pause changed; partial evidence retained")
	}
	p, err := DecodeSafePause(raw)
	if err != nil {
		return err
	}
	if p.Ledger.Pending == nil || p.Ledger.Pending.ID != request {
		return ErrBudgetRequest
	}
	if unfinished {
		p.Ledger.TerminalRequest = p.Ledger.Pending
		p.Ledger.Pending = nil
		p.Ledger.Terminal = "review_undecided"
	} else if _, err = p.Ledger.Decide(request, approve); err != nil {
		return err
	}
	if approve {
		p, w.expected, _, err = claimExact(ctx, &store, r.parent, id, request)
		if err != nil {
			return err
		}
	} else {
		next, marshalErr := json.Marshal(p)
		if marshalErr != nil {
			return marshalErr
		}
		ok, claimErr := store.ClaimSafePause(ctx, r.parent, id, raw, next)
		if claimErr != nil {
			return claimErr
		}
		if !ok {
			return ErrBudgetRequest
		}
		w.expected = next
	}
	w.ledger = p.Ledger
	decision := extensionDecision{continuation: dispatch.BudgetContinuation{Iterations: int(p.Ledger.Allowed.Iterations), Tokens: int(p.Ledger.Allowed.Tokens)}}
	if decision.continuation.Tokens < 0 {
		decision.continuation.Tokens = 0
	}
	if !approve {
		decision.err = errors.New(BudgetExtensionDeclinedMessage)
		if unfinished {
			decision.err = errors.New(BudgetReviewUndecidedMessage)
		}
	}
	e.extension = nil
	w.ready <- decision
	store.completeHandoff()
	return nil
}
func claimExact(ctx context.Context, store conversation.SafePauseStore, parent, id, request string) (SafePause, json.RawMessage, bool, error) {
	p, raw, ok, err := ClaimBudgetPause(ctx, store, parent, id, request)
	if err == nil && !ok {
		err = ErrBudgetRequest
	}
	return p, raw, ok, err
}

func (m *Manager) pauseHandler(t conversation.TaskRecord, e *execution) dispatch.BudgetPauseHandler {
	return m.continuingPauseHandler(t, e, nil, nil)
}
func (m *Manager) continuingPauseHandler(t conversation.TaskRecord, e *execution, ledger *BudgetLedger, expected json.RawMessage) dispatch.BudgetPauseHandler {
	return func(ctx context.Context, p dispatch.BudgetPause) (dispatch.BudgetContinuation, error) {
		var store scopedPauseStore
		var w *extensionWait
		var notify func(context.Context, broker.Owner, string) error
		if err := func() error {
			defer store.deliverDiagnostic() // after mu unlock, including a storage panic
			m.mu.Lock()
			defer m.mu.Unlock()
			if e.budgetFenced {
				return errBudgetUncertain
			}
			if e.stop || m.closed.Load() || ctx.Err() != nil {
				return context.Canceled
			}
			if ledger == nil {
				tokens := p.OriginalTokens
				if tokens <= 0 {
					tokens = -1
				}
				b, err := NewBudgetLedger(BudgetAllowance{int64(p.OriginalIterations), int64(tokens)}, m.budgetMultiplier)
				if err != nil {
					return err
				}
				ledger = &b
			}
			err := ledger.Charge(BudgetUsage{int64(p.Iterations) - ledger.Usage.Iterations, int64(p.Tokens) - ledger.Usage.Tokens})
			if err == nil {
				evidence := p.Partial.Text
				if len(evidence) > maxBudgetEvidenceBytes {
					evidence = evidence[:maxBudgetEvidenceBytes]
				}
				dimensions := ledger.Exhausted()
				if p.Early != nil {
					dimensions = BudgetDimensions{Iterations: p.Early.Iterations, Tokens: p.Early.Tokens}
					evidence = p.Early.Evidence
				}
				_, err = ledger.Request(dimensions, evidence)
			}
			if err != nil {
				return fmt.Errorf("budget extension: %w", err)
			}
			if p.Execution != nil {
				p.Execution.TaskID = t.ID
				p.Execution.Seal()
				if p.Execution.ParentID != t.ParentID || p.Execution.ChildID != t.ChildID || p.Execution.Task != t.Task || p.Execution.WorkDir != t.WorkDir {
					return errors.New("safe pause execution identity mismatch")
				}
			}
			partial, _ := json.Marshal(p.Partial)
			store = scopedPauseStore{SafePauseStore: m.store.(conversation.SafePauseStore), scope: e.scope, execution: e}
			ok, err := CommitBudgetPause(ctx, &store, t.ParentID, t.ID, expected, p.Checkpoint, *ledger, partial, p.Execution)
			if err == nil && !ok {
				err = errors.New("safe pause persistence rejected")
			}
			if err != nil {
				return err
			}
			w = &extensionWait{ctx: ctx, ledger: *ledger, expected: expected, ready: make(chan extensionDecision, 1)}
			e.extension = w
			store.completeHandoff()
			notify = m.budgetNotify
			return nil
		}(); err != nil {
			return dispatch.BudgetContinuation{}, err
		}
		// Scheduling only: no model request or parent wait under the manager lock.
		if notify != nil {
			if err := notify(ctx, e.owner, t.ParentID); err != nil {
				// The pause is already durable and this executor is its sole
				// continuation owner. A failed scheduling hint cannot unwind it:
				// a later parent turn may still decide the pending request.
				log.Printf("budget notification for task %s: %v; continuation retained", t.ID, err)
			}
		}
		select {
		case <-ctx.Done():
			return dispatch.BudgetContinuation{}, ctx.Err()
		case d := <-w.ready:
			ledger = &w.ledger
			expected = w.expected
			if err := ctx.Err(); err != nil {
				return dispatch.BudgetContinuation{}, err
			}
			return d.continuation, d.err
		}
	}
}

// SetBudgetLifetimeMultiplier freezes policy for newly created ledgers only.
func (m *Manager) SetBudgetLifetimeMultiplier(multiplier int64) error {
	if multiplier < 0 {
		return errors.New("budget lifetime multiplier must be positive")
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if len(m.active) != 0 {
		return errors.New("configure budget policy before accepting work")
	}
	m.budgetMultiplier = multiplier
	return nil
}
