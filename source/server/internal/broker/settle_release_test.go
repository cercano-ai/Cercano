package broker

import (
	"context"
	"errors"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
)

// A terminal drain must be able to settle a latch whose recorded cause is
// closure-transition bookkeeping: those refusals are transient but recorded as
// permanently persistence-unresolved, and no live-host reconciler exists, so
// without settlement a deferred release commit waits forever.
func TestSettleForReleaseClearsClosureLatch(t *testing.T) {
	a := NewAdmission("host")
	o := Owner{"conversation", "host", "epoch"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	if _, err := a.AttachTerminal(o, "pane"); err != nil {
		t.Fatal(err)
	}
	ticket, err := a.AdmitWork(o, PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := ticket.PersistenceFailed(CauseClosure); err != nil {
		t.Fatal(err)
	}
	c, err := a.DrainTerminal(o, "pane")
	if err != nil {
		t.Fatal(err)
	}
	drained := make(chan struct{})
	if err := c.WhenDrained(func() { close(drained) }); err != nil {
		t.Fatal(err)
	}
	// The latch blocks ordinary completion: the drain cannot finish by itself.
	if err := ticket.Complete(); err == nil {
		t.Fatal("latched ticket completed without settlement")
	}
	counts, err := c.SettleForRelease()
	if err != nil {
		t.Fatal(err)
	}
	if counts.Tickets != 1 {
		t.Fatalf("counts = %+v", counts)
	}
	select {
	case <-drained:
	case <-time.After(5 * time.Second):
		t.Fatal("drain notification blocked after settlement")
	}
	if err := c.Relinquished(); err != nil {
		t.Fatalf("relinquish after settlement: %v", err)
	}
}

// A data-write latch is genuine durable-outcome uncertainty: it must survive a
// terminal release untouched so the next owner reconciles it.
func TestSettleForReleaseKeepsDataWriteLatch(t *testing.T) {
	a := NewAdmission("host")
	o := Owner{"conversation", "host", "epoch"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	if _, err := a.AttachTerminal(o, "pane"); err != nil {
		t.Fatal(err)
	}
	ticket, err := a.AdmitWork(o, PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := ticket.PersistenceFailed(CauseWrite); err != nil {
		t.Fatal(err)
	}
	c, err := a.DrainTerminal(o, "pane")
	if err != nil {
		t.Fatal(err)
	}
	drained := make(chan struct{})
	if err := c.WhenDrained(func() { close(drained) }); err != nil {
		t.Fatal(err)
	}
	counts, err := c.SettleForRelease()
	if err != nil {
		t.Fatal(err)
	}
	if counts.Tickets != 0 {
		t.Fatalf("data latch settled: %+v", counts)
	}
	select {
	case <-drained:
		t.Fatal("drain completed despite retained data latch")
	case <-time.After(100 * time.Millisecond):
	}
	if err := ticket.Complete(); err == nil {
		t.Fatal("data latch cleared without reconciliation")
	}
	if diag := ticket.Diagnostic(); !diag.Unresolved {
		t.Fatal("data latch diagnostic lost")
	}
}

// Scoped unknown writes are genuine durable-outcome uncertainty: like data
// latches they must survive a terminal release untouched.
func TestSettleForReleaseKeepsUnknownWrite(t *testing.T) {
	a := NewAdmission("host")
	o := Owner{"conversation", "host", "epoch"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	if _, err := a.AttachTerminal(o, "pane"); err != nil {
		t.Fatal(err)
	}
	ticket, s := newTestScope(t, a, o)
	w, err := s.RegisterWrite(conversation.RequireWrite)
	if err != nil {
		t.Fatal(err)
	}
	unknown := conversation.NewStorageResult(conversation.OutcomeUnknown, context.Canceled)
	if err := w.Record(unknown); err != nil {
		t.Fatal(err)
	}
	if err := s.Finalize(nil); err != nil {
		t.Fatal(err)
	}
	c, err := a.DrainTerminal(o, "pane")
	if err != nil {
		t.Fatal(err)
	}
	drained := make(chan struct{})
	if err := c.WhenDrained(func() { close(drained) }); err != nil {
		t.Fatal(err)
	}
	counts, err := c.SettleForRelease()
	if err != nil {
		t.Fatal(err)
	}
	if counts.Tickets != 0 {
		t.Fatalf("unknown write settled: %+v", counts)
	}
	select {
	case <-drained:
		t.Fatal("drain completed despite retained unknown write")
	case <-time.After(100 * time.Millisecond):
	}
	if err := ticket.Complete(); err == nil {
		t.Fatal("unknown write cleared without reconciliation")
	}
}

// Settlement is exclusive to the explicit terminal drain: forced cutover and
// disconnected drains must keep their blockers so epoch fencing and superseded
// host semantics stay intact.
func TestSettleForReleaseRefusesNonTerminalClosures(t *testing.T) {
	a := NewAdmission("host")
	o := Owner{"conversation", "host", "epoch"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	if _, err := a.AttachOwner(o); err != nil {
		t.Fatal(err)
	}
	ticket, err := a.AdmitWork(o, PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := ticket.PersistenceFailed(CauseClosure); err != nil {
		t.Fatal(err)
	}
	forced, err := a.ForceCloseOwner(o)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := forced.SettleForRelease(); !errors.Is(err, ErrAdmissionStale) {
		t.Fatalf("forced cutover settle: %v", err)
	}
	if err := ticket.Complete(); err == nil {
		t.Fatal("forced cutover latch cleared without terminal settlement")
	}
}

// Disconnected drains keep their blockers: only an explicit terminal release
// may accept sticky failures as final.
func TestSettleForReleaseRefusesDisconnectedDrain(t *testing.T) {
	a := NewAdmission("host")
	o := Owner{"conversation", "host", "epoch"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	attachment, err := a.AttachOwner(o)
	if err != nil {
		t.Fatal(err)
	}
	ticket, err := a.AdmitWork(o, PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := ticket.PersistenceFailed(CauseClosure); err != nil {
		t.Fatal(err)
	}
	attachment.Detach()
	c, err := a.DrainDisconnected(o)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := c.SettleForRelease(); !errors.Is(err, ErrAdmissionStale) {
		t.Fatalf("disconnected drain settle: %v", err)
	}
	if err := ticket.Complete(); err == nil {
		t.Fatal("disconnected drain latch cleared without terminal settlement")
	}
}
