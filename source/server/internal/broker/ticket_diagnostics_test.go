package broker

import (
	"encoding/json"
	"strings"
	"testing"
)

func failDiagnosticOne(w *WorkTicket) error { return w.PersistenceFailed() }
func failDiagnosticTwo(w *WorkTicket) error { return w.PersistenceFailed() }

func TestTicketDiagnosticAttributionAndFences(t *testing.T) {
	a, o := fixtureAdmission(t)
	var events []DiagnosticEvent
	a.SetDiagnosticObserver(func(e DiagnosticEvent) {
		// Re-entry proves that callbacks never run under the admission lock.
		_ = a.Snapshot(o)
		events = append(events, e)
	})
	one, err := a.AdmitWork(o, CallbackWork)
	mustOK(t, err)
	two, err := a.AdmitWork(o, PersistenceWork)
	mustOK(t, err)
	host, err := a.AdmitHostWork(PersistenceWork)
	mustOK(t, err)
	one.SetDiagnosticOperation("operation-one")
	one.SetDiagnosticOperation("must-not-replace")
	original := one.Diagnostic()
	mustOK(t, one.Advance(PersistenceWork))
	mustOK(t, failDiagnosticOne(one))
	mustOK(t, failDiagnosticTwo(two))
	mustOK(t, failDiagnosticTwo(host))
	mustOK(t, failDiagnosticTwo(one)) // first cause and one event retained
	snap := a.Snapshot(o)
	if len(events) != 3 || len(snap.Tickets) != 2 || len(snap.HostTickets) != 1 {
		t.Fatalf("events=%d snapshot=%+v", len(events), snap)
	}
	d := one.Diagnostic()
	if d.ID == two.Diagnostic().ID || !strings.HasPrefix(d.ID, o.Host+"/") || d.ID != original.ID || d.OriginalOwner != o || d.OperationID != "operation-one" || d.InitialKind != CallbackWork || d.CurrentKind != PersistenceWork || d.Created.IsZero() {
		t.Fatalf("identity: %+v", d)
	}
	if d.FirstUnresolvedSource == two.Diagnostic().FirstUnresolvedSource || !strings.HasPrefix(d.FirstUnresolvedSource, "broker/ticket_diagnostics_test.go:") {
		t.Fatalf("causes: %+v %+v", d, two.Diagnostic())
	}
	if host.Diagnostic().OriginalOwner != (Owner{Host: o.Host}) {
		t.Fatal("invented host attribution")
	}
	wantErr(t, one.Complete(), ErrAdmissionBusy)
	wantErr(t, one.Advance(CallbackWork), ErrAdmissionBusy)
	c, err := a.ForceCloseOwner(o)
	mustOK(t, err)
	wantErr(t, c.Relinquished(), ErrAdmissionBusy)
	for _, w := range []*WorkTicket{one, two, host} {
		mustOK(t, w.ResolvePersistence())
		mustOK(t, w.Complete())
	}
	mustOK(t, c.Relinquished())
	replacement := Owner{o.Conversation, o.Host, "replacement"}
	mustOK(t, a.RegisterOwner(replacement))
	if one.Diagnostic().OriginalOwner != o || one.Diagnostic().ID != original.ID || one.Diagnostic().FirstUnresolvedSource != d.FirstUnresolvedSource {
		t.Fatal("original provenance changed")
	}
	if len(a.Snapshot(replacement).Tickets) != 0 {
		t.Fatal("old blockers leaked into replacement")
	}
}

func TestDiagnosticInventoryBoundedAndCopies(t *testing.T) {
	a, o := fixtureAdmission(t)
	for i := 0; i < DiagnosticLimit+9; i++ {
		w, err := a.AdmitWork(o, PersistenceWork)
		mustOK(t, err)
		mustOK(t, w.PersistenceFailed())
		h, err := a.AdmitHostWork(PersistenceWork)
		mustOK(t, err)
		mustOK(t, h.PersistenceFailed())
	}
	snap := a.Snapshot(o)
	if len(snap.Tickets) != DiagnosticLimit || len(snap.HostTickets) != DiagnosticLimit || snap.TicketsOmitted != 9 || snap.HostTicketsOmitted != 9 || len(snap.RecentTransitions) != DiagnosticLimit || snap.TransitionsEvicted != 50 {
		t.Fatalf("bounds: %+v", snap)
	}
	first := snap.Tickets[0].ID
	snap.Tickets[0].ID = "mutated"
	snap.RecentTransitions[0].Ticket.ID = "mutated"
	again := a.Snapshot(o)
	if again.Tickets[0].ID != first || again.RecentTransitions[0].Ticket.ID == "mutated" {
		t.Fatal("snapshot aliases accounting")
	}
	if len(a.Snapshot(Owner{o.Conversation, o.Host, "wrong"}).Tickets) != 0 {
		t.Fatal("wrong epoch inventory")
	}
	raw, err := json.Marshal(again)
	mustOK(t, err)
	if strings.Contains(string(raw), "/Users/") {
		t.Fatal("source path disclosed")
	}
}

func TestClosureDiagnosticLifecycle(t *testing.T) {
	a, o := fixtureAdmission(t)
	c, err := a.ForceCloseOwner(o)
	mustOK(t, err)
	reserved := a.Snapshot(o).Closure
	if reserved == nil || reserved.ID == "" || reserved.Created.IsZero() || reserved.Owner != o || reserved.Origin != "forced_cutover" || reserved.State != "reserved" {
		t.Fatalf("closure: %+v", reserved)
	}
	mustOK(t, c.Reopen())
	snap := a.Snapshot(o)
	last := snap.RecentTransitions[len(snap.RecentTransitions)-1]
	if snap.Closure != nil || last.Closure.ID != reserved.ID || last.Transition != "reopened" {
		t.Fatalf("transition: %+v", last)
	}
	c, err = a.CloseOwner(o, nil)
	mustOK(t, err)
	mustOK(t, c.Relinquished())
	snap = a.Snapshot(o)
	last = snap.RecentTransitions[len(snap.RecentTransitions)-1]
	if last.Transition != "relinquished" || last.Closure.ID == reserved.ID {
		t.Fatal("closure identity/lifecycle")
	}
}

func TestSafeFirstCause(t *testing.T) {
	a, o := fixtureAdmission(t)
	for _, cause := range []FailureCause{CauseTerminalStorage, CauseTerminalRejected, CauseExecution, CauseWrite, FailureCause("secret SQL payload"), ""} {
		w, err := a.AdmitWork(o, PersistenceWork)
		mustOK(t, err)
		mustOK(t, w.PersistenceFailed(cause))
		first := w.Diagnostic()
		mustOK(t, w.PersistenceFailed(CauseCleanup))
		if d := w.Diagnostic(); d.FirstUnresolvedReason != SafeFailureCause(cause) || d.FirstUnresolvedSource != first.FirstUnresolvedSource {
			t.Fatalf("unstable cause: %+v", d)
		}
		b, _ := json.Marshal(w.Diagnostic())
		if strings.Contains(string(b), "secret SQL") {
			t.Fatal("raw cause leaked")
		}
	}
	w, err := a.AdmitWork(o, PersistenceWork)
	mustOK(t, err)
	mustOK(t, w.PersistenceFailed())
	if w.Diagnostic().FirstUnresolvedReason != CauseUnknown {
		t.Fatal("implicit unknown")
	}
}
