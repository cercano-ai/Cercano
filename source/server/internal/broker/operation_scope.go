package broker

import (
	"time"

	"cercano/source/server/internal/conversation"
)

// OperationIdentity is captured from the admitted ticket, not the current owner.
type OperationIdentity struct {
	Owner       Owner
	TicketID    string
	OperationID string
}

// OperationScope accounts for one opt-in ticket. It cannot authorize a write
// or start a new broker admission. Register authority users before launching
// them and register each write before calling storage. Only actual joins and
// evidence from the corresponding storage attempt can settle these entries.
// All mutable state uses the admission leaf lock; no extra lock or callback is
// involved in registration, evidence reporting, sealing, or ticket removal.
// Construct via WorkTicket.OperationScope and do not copy.
type OperationScope struct {
	ticket      *WorkTicket
	identity    OperationIdentity
	done        chan struct{}
	sealed      bool
	execErr     error
	joins       map[*ScopeJoin]bool // true = reported a join/cleanup failure, still blocking
	writes      map[*WriteAttempt]writeState
	unknown     int // counts sticky unknown attempts; never used to truncate writes
	pending     int // reported known non-commit, still required
	failedJoins int
}

// OperationScope opts a ticket into scoped completion. Do not also use the
// legacy persistence latch: a legacy failure reported on a scoped ticket is
// kept and blocks it permanently. Set any diagnostic operation ID first.
func (t *WorkTicket) OperationScope() (*OperationScope, error) {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	if !t.liveLocked() {
		return nil, ErrAdmissionStale
	}
	if t.unresolved {
		return nil, ErrAdmissionBusy
	}
	if t.scope == nil {
		t.scope = &OperationScope{
			ticket:   t,
			identity: OperationIdentity{Owner: t.diagnostic.OriginalOwner, TicketID: t.diagnostic.ID, OperationID: t.diagnostic.OperationID},
			done:     make(chan struct{}),
		}
	}
	return t.scope, nil
}

func (s *OperationScope) Identity() OperationIdentity { return s.identity }

// Done closes after sealing and settlement remove this scope's ticket. It says
// nothing about durable release, unlock, or the drain callback's completion.
func (s *OperationScope) Done() <-chan struct{} { return s.done }

func (s *OperationScope) activeLocked() bool {
	return s.ticket.scope == s && s.ticket.liveLocked()
}

func (s *OperationScope) registrationErrorLocked() error {
	if !s.activeLocked() {
		return ErrAdmissionStale
	}
	if s.sealed || (s.ticket.s != nil && s.ticket.s.closed && !s.ticket.s.draining) {
		return ErrAdmissionClosed
	}
	return nil
}

// Finalize seals registration once and reports the root execution's actual
// return. The execution error is not write evidence or a cleanup failure.
// Already registered work may settle later; wait for Done for broker completion.
func (s *OperationScope) Finalize(executionErr error) error {
	a := s.ticket.a
	a.mu.Lock()
	var notify func()
	defer a.unlockAndNotify(&notify)
	if !s.activeLocked() || s.sealed {
		return ErrAdmissionStale
	}
	s.sealed, s.execErr = true, executionErr
	notify = s.finishLocked()
	return nil
}

// ExecutionResult returns the original root execution error and whether the
// root has reported its return, independently of the Done signal.
func (s *OperationScope) ExecutionResult() (error, bool) {
	s.ticket.a.mu.Lock()
	defer s.ticket.a.mu.Unlock()
	return s.execErr, s.sealed
}

func (s *OperationScope) finishLocked() func() {
	// The legacy latch has no reconciler for a scoped ticket, so it blocks here.
	if !s.sealed || len(s.joins) != 0 || len(s.writes) != 0 || s.ticket.unresolved {
		return nil
	}
	s.joins, s.writes = nil, nil
	notify := s.ticket.completeLocked()
	close(s.done)
	return notify
}

// JoinKind identifies lifetime obligations, not storage or execution outcomes.
type JoinKind uint8

const (
	JoinCallback JoinKind = iota + 1
	JoinDescendant
	JoinAccounting
	JoinCleanup
	JoinRequiredHandoff // removed only after successful transfer to the required producer
)

// ScopeJoin is an exact, once-only lifetime handle. Do not copy it.
type ScopeJoin struct {
	scope *OperationScope
	kind  JoinKind
}

func (s *OperationScope) RegisterJoin(kind JoinKind) (*ScopeJoin, error) {
	s.ticket.a.mu.Lock()
	defer s.ticket.a.mu.Unlock()
	if err := s.registrationErrorLocked(); err != nil {
		return nil, err
	}
	if kind < JoinCallback || kind > JoinRequiredHandoff {
		return nil, ErrAdmissionStale
	}
	j := &ScopeJoin{scope: s, kind: kind}
	if s.joins == nil {
		s.joins = make(map[*ScopeJoin]bool)
	}
	s.joins[j] = false
	return j, nil
}

// SoleRemaining reports whether this live join is the last obligation of a
// sealed scope. Used after producer return, before releasing dependencies
// owned by the cleanup join. This neither settles work nor grants authority.
func (j *ScopeJoin) SoleRemaining() bool {
	s := j.scope
	s.ticket.a.mu.Lock()
	defer s.ticket.a.mu.Unlock()
	failed, present := s.joins[j]
	return s.activeLocked() && s.sealed && present && !failed && len(s.joins) == 1 && len(s.writes) == 0 && !s.ticket.unresolved
}

// Joined reports actual completion of this lifetime obligation. Pass a join
// or cleanup failure here, never the ordinary execution error of joined work.
// A failure retains the blocker; there is no implicit cleanup reconciliation.
func (j *ScopeJoin) Joined(joinErr error) error {
	s := j.scope
	a := s.ticket.a
	a.mu.Lock()
	var notify func()
	defer a.unlockAndNotify(&notify)
	failed, ok := s.joins[j]
	if !s.activeLocked() || !ok || failed {
		return ErrAdmissionStale
	}
	if joinErr != nil {
		s.joins[j] = true
		s.failedJoins++
	} else {
		delete(s.joins, j)
		if len(s.joins) == 0 {
			s.joins = nil
		}
		notify = s.finishLocked()
	}
	return nil
}

// WriteAttempt belongs to one write obligation, and accepts only one result.
// An explicit retry of a known pending write returns a new attempt handle.
type WriteAttempt struct {
	scope  *OperationScope
	policy conversation.WritePolicy
}

type writeState struct {
	reported bool
	evidence conversation.MutationEvidence
}

func (s *OperationScope) RegisterWrite(policy conversation.WritePolicy) (*WriteAttempt, error) {
	s.ticket.a.mu.Lock()
	defer s.ticket.a.mu.Unlock()
	if err := s.registrationErrorLocked(); err != nil {
		return nil, err
	}
	return s.newWriteLocked(policy), nil
}

// ReservedWrite is one conditional write on the original scope. Before entry,
// the producer either skips that branch or exchanges its join for one attempt
// with the preselected policy. Neither path admits work or grants authority.
type ReservedWrite struct {
	join   *ScopeJoin
	policy conversation.WritePolicy
}

func (s *OperationScope) ReserveWrite(policy conversation.WritePolicy) (*ReservedWrite, error) {
	j, err := s.RegisterJoin(JoinRequiredHandoff)
	if err != nil {
		return nil, err
	}
	return &ReservedWrite{j, policy}, nil
}

func (r *ReservedWrite) Skip() error { return r.join.Joined(nil) }

func (r *ReservedWrite) Begin() (*WriteAttempt, error) {
	s := r.join.scope
	s.ticket.a.mu.Lock()
	defer s.ticket.a.mu.Unlock()
	if _, ok := s.joins[r.join]; !ok || !s.activeLocked() {
		return nil, ErrAdmissionStale
	}
	delete(s.joins, r.join)
	return s.newWriteLocked(r.policy), nil
}

func (s *OperationScope) newWriteLocked(policy conversation.WritePolicy) *WriteAttempt {
	w := &WriteAttempt{scope: s, policy: policy}
	if s.writes == nil {
		s.writes = make(map[*WriteAttempt]writeState)
	}
	s.writes[w] = writeState{}
	return w
}

// Record settles this attempt without returning or inspecting its ordinary
// error. The caller retains that error on result.Err. Unknown is sticky and
// never retryable here. A known refusal or rollback may still be required.
func (w *WriteAttempt) Record(result conversation.StorageResult) error {
	deliver, err := w.record(result)
	if deliver != nil {
		deliver()
	}
	return err
}

// RecordDeferred settles the attempt exactly as Record does, but returns any
// diagnostic observer delivery to the caller. A non-nil delivery must run
// once after releasing caller locks, including on panic unwind.
func (w *WriteAttempt) RecordDeferred(result conversation.StorageResult) (deliver func(), err error) {
	return w.record(result)
}

func (w *WriteAttempt) record(result conversation.StorageResult) (func(), error) {
	s := w.scope
	a := s.ticket.a
	a.mu.Lock()
	var notify, deliver func()
	defer a.unlockAndNotify(&notify)
	state, ok := s.writes[w]
	if !s.activeLocked() || !ok || state.reported {
		return nil, ErrAdmissionStale
	}
	switch w.policy.Disposition(result) {
	case conversation.WriteFulfilled, conversation.WriteAbandoned:
		delete(s.writes, w)
		if len(s.writes) == 0 {
			s.writes = nil
		}
		notify = s.finishLocked()
	case conversation.WritePending:
		s.pending++
		s.writes[w] = writeState{reported: true, evidence: result.Evidence()}
	case conversation.WriteUncertain:
		s.writes[w] = writeState{reported: true, evidence: conversation.OutcomeUnknown}
		s.unknown++
		if s.unknown == 1 {
			cause := CauseUnknown
			// Only the input append registers this policy. It identifies the
			// operation, not what happened to the write in storage.
			if w.policy == conversation.AbandonCanceledInput {
				cause = CauseTurnWrite
			}
			if s.ticket.diagnostic.FirstUnresolvedReason == "" {
				s.ticket.diagnostic.FirstUnresolvedReason = cause
				s.ticket.diagnostic.FirstUnresolvedSource = diagnosticCallsite(2) // caller of Record or RecordDeferred
			}
			if s.ticket.diagnostic.FirstFailure.At.IsZero() {
				s.ticket.diagnostic.FirstFailure = FailureDiagnostic{At: time.Now().UTC(), Phase: PhaseUnknown, Category: cause, Mutation: MutationUnknown}
			}
			event := a.ticketEventLocked(s.ticket, "scope_persistence_unresolved")
			if observer := a.diagnosticObserver; observer != nil {
				deliver = func() { observer(*event) }
			}
		}
	}
	return deliver, nil
}

func (s *OperationScope) retryFencedLocked() bool {
	session := s.ticket.s
	return session != nil && session.closed && !session.draining
}

// Retry starts a new attempt for the same required obligation only after
// positive non-commit evidence. It does not schedule a retry or grant authority.
// This is settlement of already registered work, not late registration.
func (w *WriteAttempt) Retry() (*WriteAttempt, error) {
	s := w.scope
	s.ticket.a.mu.Lock()
	defer s.ticket.a.mu.Unlock()
	state, ok := s.writes[w]
	if !s.activeLocked() || !ok {
		return nil, ErrAdmissionStale
	}
	if s.retryFencedLocked() {
		return nil, ErrAdmissionClosed
	}
	if !state.reported || (state.evidence != conversation.OutcomeNotEntered && state.evidence != conversation.OutcomeRolledBack) {
		return nil, ErrAdmissionBusy
	}
	next := &WriteAttempt{scope: s, policy: w.policy}
	delete(s.writes, w)
	s.writes[next] = writeState{}
	s.pending--
	return next, nil
}

func (t *WorkTicket) uncertainLocked() bool {
	return t.unresolved || (t.scope != nil && t.scope.unknown != 0)
}

// SettleCounts reports the bookkeeping-class latches that SettleForRelease
// accepted, for deferral logging only.
type SettleCounts struct {
	Tickets int // closure-transition latches accepted at terminal release
}

// bookkeepingCause reports whether a latch cause originates exclusively from
// admission-closure bookkeeping: child-session CloseOwner/Relinquished
// refusals (prepared_worker.go) and release-commit transition failures
// (coexistence.go). No data write can produce these causes, so a ticket
// latched with one never observed an uncertain durable outcome.
func bookkeepingCause(c FailureCause) bool {
	return c == CauseClosure || c == CauseRelinquish
}

// SettleForRelease accepts, at an explicit terminal drain only, latches whose
// recorded cause is closure-transition bookkeeping. Those refusals are
// transient (a worker stream still attached, a child drain not finished) but
// the latch records them as permanently persistence-unresolved, and no
// live-host reconciler exists to clear them: without this step a terminal
// release whose drain contains such a latch never commits and the
// conversation silently stays owned until the host dies. Settling never claims
// the writes resolved: acceptance records a persistence_settled diagnostic
// transition, and the durable release lets the next owner reconcile exactly
// as dead-owner recovery does. Every other blocker keeps its stickiness by
// design: data-write latches (CauseWrite, CauseTurnWrite, ...) and scoped
// unknown writes are genuine durable-outcome uncertainty and are never
// settled. Forced-cutover and disconnected drains also keep their blockers:
// only a terminal drain may settle.
func (c *Closure) SettleForRelease() (SettleCounts, error) {
	var counts SettleCounts
	c.a.mu.Lock()
	if c.done || c.s == nil || c.a.sessionLocked(c.s.owner) != c.s || c.s.closure != c || !c.s.draining || !c.s.terminalDrain {
		c.a.mu.Unlock()
		return counts, ErrAdmissionStale
	}
	var deliver []func()
	var notifyDrained []func()
	for t := range c.s.work {
		if !t.unresolved || !bookkeepingCause(t.diagnostic.FirstUnresolvedReason) {
			continue
		}
		t.unresolved = false
		counts.Tickets++
		event := c.a.ticketEventLocked(t, "persistence_settled")
		if observer := c.a.diagnosticObserver; observer != nil {
			e := event
			deliver = append(deliver, func() { observer(*e) })
		}
		if sc := t.scope; sc != nil {
			// A legacy latch on a scoped ticket blocks its finish; with the
			// latch accepted the scope can complete normally.
			if notify := sc.finishLocked(); notify != nil {
				notifyDrained = append(notifyDrained, notify)
			}
			continue
		}
		if t.liveLocked() {
			if notify := t.completeLocked(); notify != nil {
				notifyDrained = append(notifyDrained, notify)
			}
		}
	}
	c.a.mu.Unlock()
	for _, d := range deliver {
		d()
	}
	for _, notify := range notifyDrained {
		go notify()
	}
	return counts, nil
}
