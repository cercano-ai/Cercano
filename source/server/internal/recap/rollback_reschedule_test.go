package recap

import (
	"context"
	"errors"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

// firstOutcomeRecapStore supplies a preconfigured StorageResult for the first
// recap write attempt and commits normally afterwards. It models the storage
// boundary the generator cannot see past.
type firstOutcomeRecapStore struct {
	*fakeStore
	mu      sync.Mutex
	first   conversation.StorageResult
	replied bool
}

func (s *firstOutcomeRecapStore) UpdateRecapResult(ctx context.Context, id, text string) conversation.StorageResult {
	s.mu.Lock()
	defer s.mu.Unlock()
	if !s.replied {
		s.replied = true
		return s.first
	}
	return conversation.NewStorageResult(conversation.OutcomeCommitted, s.UpdateRecap(ctx, id, text))
}

type scopedRecapFixture struct {
	g         *Generator
	store     *firstOutcomeRecapStore
	admission *broker.Admission
	owner     broker.Owner
	schedule  func() *ScheduledWork
}

func newScopedRecapFixture(t *testing.T, first conversation.StorageResult) *scopedRecapFixture {
	t.Helper()
	ctx := context.Background()
	store := &firstOutcomeRecapStore{
		fakeStore: &fakeStore{
			// The user-named guard skips title inference: one write per run.
			info:    conversation.Info{TitleSource: "user"},
			turns:   []conversation.Turn{{Role: "user", Content: "hello"}},
			updated: make(chan string, 2),
		},
		first: first,
	}
	f := &scopedRecapFixture{store: store}
	f.g = New(store, func(context.Context, string) (string, error) { return "summary", nil }, 0, 10)
	t.Cleanup(func() { _ = f.g.Close(ctx) })
	f.admission = broker.NewAdmission("host")
	f.owner = broker.Owner{Conversation: "c", Host: "host", Epoch: "epoch"}
	if err := f.admission.RegisterOwner(f.owner); err != nil {
		t.Fatal(err)
	}
	if _, err := f.admission.AttachTerminal(f.owner, "terminal"); err != nil {
		t.Fatal(err)
	}
	f.schedule = func() *ScheduledWork {
		t.Helper()
		w, err := f.g.ScheduleScoped(ctx, f.owner,
			func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
				ticket, err := f.admission.AdmitWork(o, k)
				return ctx, ticket, err
			},
			func(ctx context.Context, _ func(error)) context.Context { return ctx })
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
	return f
}

// Agreed behavior: a generated recap is optional content. A proven rollback or
// proven not-entered save is reported to the caller and abandoned, so the
// terminal can be released with no second run.
func TestScopedRecapProvenRollbackAndNotEnteredReleaseTerminalWithoutSecondRun(t *testing.T) {
	for name, first := range map[string]conversation.StorageResult{
		"rollback":    conversation.NewStorageResult(conversation.OutcomeRolledBack, errors.New("injected recap rollback")),
		"not entered": conversation.NewStorageResult(conversation.OutcomeNotEntered, errors.New("injected recap refusal")),
	} {
		t.Run(name, func(t *testing.T) {
			f := newScopedRecapFixture(t, first)
			w := f.schedule()
			if !errors.Is(w.Err, first.Err) {
				t.Fatalf("failed save not visible: got %v, want %v", w.Err, first.Err)
			}
			if len(f.store.recaps) != 0 {
				t.Fatalf("abandoned save must not be replayed: recaps=%v", f.store.recaps)
			}
			closure, err := f.admission.DrainTerminal(f.owner, "terminal")
			if err != nil {
				t.Fatal(err)
			}
			if tickets := f.admission.Snapshot(f.owner).Tickets; len(tickets) != 0 {
				t.Fatalf("unexpected release blockers: %+v", tickets)
			}
			if err := closure.Relinquished(); err != nil {
				t.Fatalf("terminal release: %v", err)
			}
		})
	}
}

// Unknown evidence can never become a proven outcome, so it is sticky: the
// failed save stays visible and the terminal release remains blocked even
// after a release-drain settle attempt.
func TestScopedRecapUnknownOutcomeStillBlocksRelease(t *testing.T) {
	unknown := errors.New("injected unknown recap outcome")
	f := newScopedRecapFixture(t, conversation.NewStorageResult(conversation.OutcomeUnknown, unknown))
	w := f.schedule()
	if !errors.Is(w.Err, unknown) || !errors.Is(w.Err, broker.ErrAdmissionBusy) {
		t.Fatalf("unknown outcome must remain visible and busy: err=%v joinErr=%v", w.Err, w.JoinErr)
	}
	if len(f.store.recaps) != 0 {
		t.Fatalf("unknown outcome must not be replayed: recaps=%v", f.store.recaps)
	}
	closure, err := f.admission.DrainTerminal(f.owner, "terminal")
	if err != nil {
		t.Fatal(err)
	}
	tickets := f.admission.Snapshot(f.owner).Tickets
	if len(tickets) != 1 || tickets[0].Scope != (broker.ScopeDiagnostic{Sealed: true, UnknownWrites: 1}) {
		t.Fatalf("unexpected release blockers: %+v", tickets)
	}
	if err := closure.Relinquished(); !errors.Is(err, broker.ErrAdmissionBusy) {
		t.Fatalf("release: got %v, want busy", err)
	}
	if counts, err := closure.SettleForRelease(); err != nil || counts.Tickets != 0 {
		t.Fatalf("unknown scoped write must not be settled: counts=%+v err=%v", counts, err)
	}
	if tickets := f.admission.Snapshot(f.owner).Tickets; len(tickets) != 1 {
		t.Fatalf("unknown outcome must still block: %+v", tickets)
	}
	if err := closure.Relinquished(); !errors.Is(err, broker.ErrAdmissionBusy) {
		t.Fatalf("release after settle attempt: got %v, want busy", err)
	}
}
