package recap

import (
	"context"
	"errors"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

type rollbackOnceRecapStore struct {
	*fakeStore
	rollback error
}

func (s *rollbackOnceRecapStore) UpdateRecapResult(ctx context.Context, id, text string) conversation.StorageResult {
	if err := s.rollback; err != nil {
		s.rollback = nil
		return conversation.NewStorageResult(conversation.OutcomeRolledBack, err)
	}
	return conversation.NewStorageResult(conversation.OutcomeCommitted, s.UpdateRecap(ctx, id, text))
}

// Characterizes the release blocker: a fresh schedule has a fresh ticket, not
// the retry handle for the previous schedule's required write.
func TestScopedRecapRescheduleAfterRollbackRetainsFirstTicket(t *testing.T) {
	ctx := context.Background()
	rollback := errors.New("injected recap rollback")
	store := &rollbackOnceRecapStore{&fakeStore{info: conversation.Info{TitleSource: "user"}, turns: []conversation.Turn{{Role: "user", Content: "hello"}}, updated: make(chan string, 2)}, rollback}
	g := New(store, func(context.Context, string) (string, error) { return "summary", nil }, 0, 10)
	defer g.Close(ctx)
	a := broker.NewAdmission("host")
	o := broker.Owner{Conversation: "c", Host: "host", Epoch: "epoch"}
	if err := a.RegisterOwner(o); err != nil {
		t.Fatal(err)
	}
	if _, err := a.AttachTerminal(o, "terminal"); err != nil {
		t.Fatal(err)
	}
	schedule := func() *ScheduledWork {
		t.Helper()
		w, err := g.ScheduleScoped(ctx, o, func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
			ticket, err := a.AdmitWork(o, k)
			return ctx, ticket, err
		}, func(ctx context.Context, _ func(error)) context.Context { return ctx })
		if err != nil {
			t.Fatal(err)
		}
		select {
		case <-w.Done:
		case <-time.After(3 * time.Second):
			t.Fatal("recap did not finish")
		}
		return w
	}
	first := schedule()
	if !errors.Is(first.Err, rollback) {
		t.Fatalf("first run: %v", first.Err)
	}
	second := schedule()
	if second.Err != nil || len(store.recaps) != 1 || store.recaps[0] != "summary" {
		t.Fatalf("second run: err=%v saved=%v", second.Err, store.recaps)
	}
	closure, err := a.DrainTerminal(o, "terminal")
	if err != nil {
		t.Fatal(err)
	}
	tickets := a.Snapshot(o).Tickets
	if len(tickets) != 1 || tickets[0].ID != first.Ticket.Diagnostic().ID || tickets[0].Scope != (broker.ScopeDiagnostic{Sealed: true, RequiredWritesPending: 1}) {
		t.Fatalf("unexpected release blockers: %+v", tickets)
	}
	if err := closure.Relinquished(); !errors.Is(err, broker.ErrAdmissionBusy) {
		t.Fatalf("release: got %v, want busy", err)
	}
}
