package broker

import (
	"context"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
)

func newTestScope(t *testing.T, a *Admission, o Owner) (*WorkTicket, *OperationScope) {
	t.Helper()
	ticket, err := a.AdmitWork(o, PersistenceWork)
	mustOK(t, err)
	ticket.SetDiagnosticOperation("test-op")
	s, err := ticket.OperationScope()
	mustOK(t, err)
	return ticket, s
}

func scopeResult(e conversation.MutationEvidence) conversation.StorageResult {
	return conversation.NewStorageResult(e, nil)
}

func requireScopeBlocked(t *testing.T, s *OperationScope) {
	t.Helper()
	select {
	case <-s.Done():
		t.Fatal("scope completed with an outstanding obligation")
	default:
	}
}

func requireScopeDone(t *testing.T, s *OperationScope) {
	t.Helper()
	select {
	case <-s.Done():
	default:
		t.Fatal("scope did not complete synchronously after last obligation settled")
	}
}

func TestOperationScopeRequiredWriteAndJoin(t *testing.T) {
	a, o := fixtureAdmission(t)
	ticket, s := newTestScope(t, a, o)
	j, err := s.RegisterJoin(JoinDescendant)
	mustOK(t, err)
	w, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	aux, err := s.RegisterWrite(conversation.AbandonBeforeEntry)
	mustOK(t, err)
	mustOK(t, aux.Record(scopeResult(conversation.OutcomeNotEntered)))
	mustOK(t, w.Record(scopeResult(conversation.OutcomeRolledBack)))
	mustOK(t, s.Finalize(context.Canceled))
	wantErr(t, ticket.Complete(), ErrAdmissionBusy)
	wantErr(t, ticket.ResolvePersistence(), ErrAdmissionStale)
	if got, reported := s.ExecutionResult(); got != context.Canceled || !reported {
		t.Fatalf("execution result = (%v, %t)", got, reported)
	}
	d := ticket.Diagnostic()
	if d.Unresolved || d.Scope != (ScopeDiagnostic{Sealed: true, OutstandingJoins: 1, RequiredWritesPending: 1}) {
		t.Fatalf("known rollback is pending, not unknown: %+v", d)
	}
	requireScopeBlocked(t, s)
	next, err := w.Retry()
	mustOK(t, err)
	wantErr(t, w.Record(scopeResult(conversation.OutcomeCommitted)), ErrAdmissionStale)
	mustOK(t, next.Record(scopeResult(conversation.OutcomeCommitted)))
	requireScopeBlocked(t, s)
	mustOK(t, j.Joined(nil))
	requireScopeDone(t, s)
	if s.joins != nil || s.writes != nil || len(a.Snapshot(o).Tickets) != 0 {
		t.Fatal("settled bookkeeping retained")
	}
}

func TestOperationScopeIndependentUnknowns(t *testing.T) {
	a, o := fixtureAdmission(t)
	ticket, s := newTestScope(t, a, o)
	first, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	second, err := s.RegisterWrite(conversation.AbandonIfNotApplied)
	mustOK(t, err)
	third, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	j, err := s.RegisterJoin(JoinCleanup)
	mustOK(t, err)
	mustOK(t, first.Record(conversation.StorageResult{}))
	original := ticket.Diagnostic()
	mustOK(t, second.Record(conversation.NewStorageResult(conversation.OutcomeUnknown, context.Canceled)))
	mustOK(t, third.Record(scopeResult(conversation.OutcomeNoOp)))
	mustOK(t, j.Joined(context.DeadlineExceeded))
	wantErr(t, j.Joined(nil), ErrAdmissionStale)
	mustOK(t, s.Finalize(context.Canceled))
	wantErr(t, s.Finalize(nil), ErrAdmissionStale)
	wantErr(t, first.Record(scopeResult(conversation.OutcomeCommitted)), ErrAdmissionStale)
	_, err = second.Retry()
	wantErr(t, err, ErrAdmissionBusy)
	d := ticket.Diagnostic()
	if !d.Unresolved || d.FirstUnresolvedSource == "" || d.FirstUnresolvedSource != original.FirstUnresolvedSource ||
		d.Scope != (ScopeDiagnostic{Sealed: true, OutstandingJoins: 1, JoinFailures: 1, UnknownWrites: 2}) {
		t.Fatalf("independent blockers not preserved: %+v", d)
	}
	c, err := a.ForceCloseOwner(o)
	mustOK(t, err)
	n, unknown, err := c.Pending()
	mustOK(t, err)
	status, err := c.Status()
	mustOK(t, err)
	if status != (ClosureStatus{Tickets: 1, UncertainTickets: 1, UnknownWrites: 2, FailedJoins: 1}) {
		t.Fatalf("mixed status = %+v", status)
	}
	if n != 1 || unknown != 1 { // Closure counts tickets, not writes.
		t.Fatalf("pending = (%d, %d)", n, unknown)
	}
	wantErr(t, c.Relinquished(), ErrAdmissionBusy)
	requireScopeBlocked(t, s)
}

func TestOperationScopeRegistrationVsFinalize(t *testing.T) {
	for _, write := range []bool{false, true} {
		a, o := fixtureAdmission(t)
		_, s := newTestScope(t, a, o)
		start := make(chan struct{})
		sealed := make(chan error, 1)
		type registration struct {
			settle func() error
			err    error
		}
		registered := make(chan registration, 1)
		go func() {
			<-start
			sealed <- s.Finalize(nil)
		}()
		go func() {
			<-start
			if write {
				w, err := s.RegisterWrite(conversation.RequireWrite)
				registered <- registration{func() error { return w.Record(scopeResult(conversation.OutcomeCommitted)) }, err}
			} else {
				j, err := s.RegisterJoin(JoinCallback)
				registered <- registration{func() error { return j.Joined(nil) }, err}
			}
		}()
		close(start)
		reg := <-registered
		mustOK(t, <-sealed)
		if reg.err == nil {
			requireScopeBlocked(t, s)
			mustOK(t, reg.settle())
		} else {
			wantErr(t, reg.err, ErrAdmissionStale)
		}
		requireScopeDone(t, s)
		_, err := s.RegisterJoin(JoinCallback)
		wantErr(t, err, ErrAdmissionStale)
	}
}

func TestOperationScopeCallbackVsTerminalClose(t *testing.T) {
	a, o := fixtureAdmission(t)
	_, err := a.AttachTerminal(o, "terminal")
	mustOK(t, err)
	ticket, s := newTestScope(t, a, o)
	if got := s.Identity(); got.Owner != o || got.TicketID != ticket.Diagnostic().ID || got.OperationID != "test-op" {
		t.Fatalf("scope identity = %+v", got)
	}
	j, err := s.RegisterJoin(JoinCallback)
	mustOK(t, err)
	guard, err := s.RegisterJoin(JoinAccounting)
	mustOK(t, err)
	mustOK(t, s.Finalize(nil))
	start := make(chan struct{})
	joined := make(chan error, 1)
	type closeResult struct {
		c   *Closure
		err error
	}
	closed := make(chan closeResult, 1)
	go func() {
		<-start
		joined <- j.Joined(nil)
	}()
	go func() {
		<-start
		c, err := a.DrainTerminal(o, "terminal")
		closed <- closeResult{c, err}
	}()
	close(start)
	result := <-closed
	mustOK(t, result.err)
	mustOK(t, <-joined)
	c := result.c
	wantErr(t, c.Relinquished(), ErrAdmissionBusy)
	_, err = a.AdmitWork(o, ForegroundWork)
	wantErr(t, err, ErrAdmissionClosed)
	drained := make(chan bool, 1)
	mustOK(t, c.WhenDrained(func() { drained <- c.Drained() })) // re-enters admission
	mustOK(t, guard.Joined(nil))
	requireScopeDone(t, s)
	select {
	case ok := <-drained:
		if !ok {
			t.Fatal("notification before stable drain")
		}
	case <-time.After(5 * time.Second):
		t.Fatal("drain notification did not complete")
	}
	mustOK(t, c.Relinquished())
	next := o
	next.Epoch = "epoch-2"
	mustOK(t, a.RegisterOwner(next))
	_, replacement := newTestScope(t, a, next)
	wantErr(t, j.Joined(nil), ErrAdmissionStale)
	wantErr(t, s.Finalize(nil), ErrAdmissionStale)
	requireScopeBlocked(t, replacement)
	mustOK(t, replacement.Finalize(nil))
}

func TestOperationScopeDiagnosticLimits(t *testing.T) {
	a, o := fixtureAdmission(t)
	var first *WorkTicket
	const count = DiagnosticLimit + 3
	for i := 0; i < count; i++ {
		ticket, s := newTestScope(t, a, o)
		if i == 0 {
			first = ticket
		}
		w, err := s.RegisterWrite(conversation.RequireWrite)
		mustOK(t, err)
		mustOK(t, w.Record(conversation.StorageResult{}))
		mustOK(t, s.Finalize(nil))
	}
	c, err := a.ForceCloseOwner(o)
	mustOK(t, err)
	d := a.Snapshot(o)
	if len(d.Tickets) != DiagnosticLimit || d.TicketsOmitted != 3 || len(d.RecentTransitions) != DiagnosticLimit ||
		d.TransitionsEvicted != 4 || d.UnresolvedWork != count || d.Work[PersistenceWork] != count {
		t.Fatalf("snapshot bounds/totals: listed %d, omitted %d, transitions %d, evicted %d, unknown %d, work %v",
			len(d.Tickets), d.TicketsOmitted, len(d.RecentTransitions), d.TransitionsEvicted, d.UnresolvedWork, d.Work)
	}
	if first.Diagnostic().FirstUnresolvedSource == "" {
		t.Fatal("history eviction lost ticket evidence")
	}
	n, unknown, err := c.Pending()
	mustOK(t, err)
	if n != count || unknown != count {
		t.Fatalf("pending = (%d, %d)", n, unknown)
	}
	wantErr(t, c.Relinquished(), ErrAdmissionBusy)
}

// A scoped unknown write must reach the uncertainty observer exactly once, as
// the legacy PersistenceFailed path does, and must carry first-failure metadata.
func TestOperationScopeUnknownWriteNotifiesObserver(t *testing.T) {
	a, o := fixtureAdmission(t)
	events := make(chan DiagnosticEvent, 4)
	a.SetDiagnosticObserver(func(e DiagnosticEvent) { events <- e })
	ticket, s := newTestScope(t, a, o)
	first, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	second, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	mustOK(t, first.Record(conversation.StorageResult{}))
	mustOK(t, second.Record(conversation.StorageResult{}))
	select {
	case e := <-events:
		if e.Transition != "scope_persistence_unresolved" || e.Ticket == nil || !e.Ticket.Unresolved || e.Ticket.ID != ticket.Diagnostic().ID {
			t.Fatalf("unexpected event: %+v", e)
		}
	default:
		t.Fatal("observer did not receive the first scoped unknown write")
	}
	select {
	case e := <-events:
		t.Fatalf("second unknown write emitted another event: %+v", e)
	default:
	}
	d := ticket.Diagnostic()
	if d.FirstFailure.At.IsZero() || d.FirstFailure.Mutation != MutationUnknown || d.FirstFailure.Category != CauseUnknown {
		t.Fatalf("first failure not recorded: %+v", d.FirstFailure)
	}
}

// The scope contract says not to combine it with the legacy latch. If a
// producer does so anyway, the reported uncertainty must not be dropped: the
// ticket has to stay blocked instead of completing when the scope settles.
func TestOperationScopeLegacyLatchFailsClosed(t *testing.T) {
	a, o := fixtureAdmission(t)
	ticket, s := newTestScope(t, a, o)
	w, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	mustOK(t, ticket.PersistenceFailed(CauseCleanup))
	mustOK(t, w.Record(scopeResult(conversation.OutcomeCommitted)))
	mustOK(t, s.Finalize(nil))
	requireScopeBlocked(t, s)
	wantErr(t, ticket.Complete(), ErrAdmissionBusy)
	wantErr(t, ticket.ResolvePersistence(), ErrAdmissionStale)
	d := ticket.Diagnostic()
	if !d.Unresolved || d.FirstUnresolvedReason != CauseCleanup {
		t.Fatalf("legacy uncertainty lost on a scoped ticket: %+v", d)
	}
	c, err := a.ForceCloseOwner(o)
	mustOK(t, err)
	n, unknown, err := c.Pending()
	mustOK(t, err)
	if n != 1 || unknown != 1 {
		t.Fatalf("pending = (%d, %d)", n, unknown)
	}
	wantErr(t, c.Relinquished(), ErrAdmissionBusy)
}

func TestOperationScopeFirstUnresolved(t *testing.T) {
	for _, order := range []string{"legacy-first", "scope-first"} {
		t.Run(order, func(t *testing.T) {
			a, o := fixtureAdmission(t)
			ticket, s := newTestScope(t, a, o)
			w, err := s.RegisterWrite(conversation.RequireWrite)
			mustOK(t, err)
			first := func() error { return ticket.PersistenceFailed(CauseCleanup) }
			second := func() error { return w.Record(conversation.StorageResult{}) }
			if order == "scope-first" {
				first, second = second, first
			}
			mustOK(t, first())
			before := ticket.Diagnostic()
			mustOK(t, second())
			after := ticket.Diagnostic()
			if before.FirstUnresolvedSource == "" || before.FirstUnresolvedSource != after.FirstUnresolvedSource || before.FirstUnresolvedReason != after.FirstUnresolvedReason || before.FirstFailure != after.FirstFailure {
				t.Fatalf("first unresolved changed: %s -> %s", before.FirstUnresolvedReason, after.FirstUnresolvedReason)
			}
		})
	}
}

func TestOperationScopeLegacyNonPersistenceReport(t *testing.T) {
	a, o := fixtureAdmission(t)
	ticket, err := a.AdmitWork(o, ForegroundWork)
	mustOK(t, err)
	s, err := ticket.OperationScope()
	mustOK(t, err)
	mustOK(t, ticket.PersistenceFailed(CauseCleanup))
	mustOK(t, s.Finalize(nil))
	requireScopeBlocked(t, s)
	wantErr(t, ticket.ResolvePersistence(), ErrAdmissionStale)
}

func TestOperationScopeClosureStatus(t *testing.T) {
	for _, mode := range []string{"force", "terminal"} {
		t.Run(mode, func(t *testing.T) {
			a, o := fixtureAdmission(t)
			_, err := a.AttachTerminal(o, "term")
			mustOK(t, err)
			_, s := newTestScope(t, a, o)
			w, err := s.RegisterWrite(conversation.RequireWrite)
			mustOK(t, err)
			mustOK(t, s.Finalize(nil))
			var c *Closure
			if mode == "force" {
				c, err = a.ForceCloseOwner(o)
			} else {
				c, err = a.DrainTerminal(o, "term")
			}
			mustOK(t, err)
			check := func(want ClosureStatus) {
				t.Helper()
				got, err := c.Status()
				mustOK(t, err)
				if got != want {
					t.Fatalf("status = %+v; want %+v", got, want)
				}
			}
			check(ClosureStatus{Tickets: 1})
			mustOK(t, w.Record(scopeResult(conversation.OutcomeRolledBack)))
			if mode == "force" {
				check(ClosureStatus{Tickets: 1, FencedRequiredWrites: 1})
				_, err = w.Retry()
				wantErr(t, err, ErrAdmissionClosed)
				wantErr(t, c.Relinquished(), ErrAdmissionBusy)
				return
			}
			check(ClosureStatus{Tickets: 1})
			w, err = w.Retry()
			mustOK(t, err)
			mustOK(t, w.Record(scopeResult(conversation.OutcomeCommitted)))
			check(ClosureStatus{})
			mustOK(t, c.Relinquished())
			_, err = c.Status()
			wantErr(t, err, ErrAdmissionStale)
		})
	}
}

func TestOperationScopeFencedReservation(t *testing.T) {
	a, o := fixtureAdmission(t)
	_, s := newTestScope(t, a, o)
	terminal, err := s.ReserveWrite(conversation.RequireWrite)
	mustOK(t, err)
	skipped, err := s.ReserveWrite(conversation.RequireWrite)
	mustOK(t, err)
	independent, err := s.RegisterWrite(conversation.RequireWrite)
	mustOK(t, err)
	closure, err := a.ForceCloseOwner(o)
	mustOK(t, err)
	_, err = a.AdmitWork(o, TaskAcceptanceWork)
	wantErr(t, err, ErrAdmissionClosed)
	_, err = s.ReserveWrite(conversation.RequireWrite)
	wantErr(t, err, ErrAdmissionClosed)
	_, err = s.RegisterWrite(conversation.RequireWrite)
	wantErr(t, err, ErrAdmissionClosed)
	_, err = s.RegisterJoin(JoinCallback)
	wantErr(t, err, ErrAdmissionClosed)
	mustOK(t, s.Finalize(nil))
	mustOK(t, independent.Record(scopeResult(conversation.OutcomeUnknown)))
	mustOK(t, skipped.Skip())
	_, err = skipped.Begin()
	wantErr(t, err, ErrAdmissionStale)
	attempt, err := terminal.Begin()
	mustOK(t, err)
	mustOK(t, attempt.Record(scopeResult(conversation.OutcomeCommitted)))
	_, err = terminal.Begin()
	wantErr(t, err, ErrAdmissionStale)
	wantErr(t, terminal.Skip(), ErrAdmissionStale)
	st, err := closure.Status()
	mustOK(t, err)
	if st.UnknownWrites != 1 || st.Tickets != 1 {
		t.Fatalf("lost independent obligation: %+v", st)
	}
	requireScopeBlocked(t, s)
}
