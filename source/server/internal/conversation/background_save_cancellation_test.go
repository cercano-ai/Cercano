package conversation_test

import (
	"context"
	"errors"
	"fmt"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
)

// The turn that scheduled a background save cancels its context when it ends.
// Whatever point the save has reached, that alone must not block release: a
// save that started finishes, and one that did not start is refused.
func TestBackgroundSaveCancellationReleasesOwner(t *testing.T) {
	for _, tc := range []struct {
		name       string
		compaction bool
		commit     int  // cancel just before this commit
		opening    bool // cancel while the checkpoint waits to open its transaction
		inference  bool // cancel before any save starts
	}{
		{name: "recap-commit", commit: 1},
		{name: "title-commit", commit: 2},
		{name: "recap-not-started", inference: true},
		{name: "checkpoint-opening", compaction: true, opening: true},
		{name: "checkpoint-commit", compaction: true, commit: 1},
		{name: "usage-commit", compaction: true, commit: 2},
		{name: "checkpoint-not-started", compaction: true, inference: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			ctx, stop := context.WithTimeout(t.Context(), 10*time.Second)
			defer stop()
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			path := filepath.Join(t.TempDir(), "test.db")
			must(conversation.PrepareCoexistence(ctx, path))
			s, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
			must(err)
			defer s.Close()
			lease, err := conversation.AcquireOwnership(ctx, s, "c", "host")
			must(err)
			defer lease.Close()
			seed := conversation.WithOwnership(ctx, lease)
			must(s.EnsureConversation(seed, "c", "", ""))
			for i := range 12 {
				must(s.Append(seed, conversation.Turn{ID: fmt.Sprint(i), ConversationID: "c", Role: "user", Content: strings.Repeat("context evidence ", 500), CreatedAt: time.Unix(int64(i+100), 0)}))
			}
			a := broker.NewAdmission("host")
			owner := broker.Owner{Conversation: "c", Host: "host", Epoch: lease.Epoch()}
			must(a.RegisterOwner(owner))

			turn, endTurn := context.WithCancel(ctx)
			defer endTurn()
			begin := func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
				ticket, err := a.AdmitWork(o, k)
				ctx = conversation.WithOwnership(ctx, lease)
				return conversation.CancelAtCommitForTest(ctx, tc.commit, endTurn), ticket, err
			}
			var ticket *broker.WorkTicket
			var done chan struct{}
			var joinErr func() error
			if tc.compaction {
				var write compactiongen.ScopedWrite
				armed := false
				g := compactiongen.New(s, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
					if tc.inference {
						endTurn()
					}
					if tc.opening && !armed {
						armed = true
						conversation.CancelNextTxWaitForTest(t, ctx, s, endTurn)
					}
					return compaction.StructuredSummary{Goal: "g"}, nil
				}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), 0)
				g.SetEnabled(true)
				defer g.Close(context.Background())
				g.SetContextUsageFn(func(ctx context.Context, id string, sent, raw int) {
					_ = write(conversation.RequireWrite, func() conversation.StorageResult {
						return s.(interface {
							SaveContextUsageResult(context.Context, conversation.ContextUsage) conversation.StorageResult
						}).SaveContextUsageResult(ctx, conversation.ContextUsage{ConversationID: id, TokensUsed: sent, RawTokens: raw})
					})
				})
				w, err := g.ScheduleScoped(turn, owner, begin, func(ctx context.Context, unknown func(error), scoped compactiongen.ScopedWrite) context.Context {
					write = scoped
					return persistence.BindScopedCompaction(ctx, unknown, scoped)
				})
				must(err)
				ticket, done, joinErr = w.Ticket, w.Done, func() error { return w.JoinErr }
			} else {
				g := recap.New(s, func(context.Context, string) (string, error) {
					if tc.inference {
						endTurn()
					}
					return "saved", nil
				}, 0, 10)
				defer g.Close(context.Background())
				w, err := g.ScheduleScoped(turn, owner, begin, persistence.BindScopedRecap)
				must(err)
				ticket, done, joinErr = w.Ticket, w.Done, func() error { return w.JoinErr }
			}
			select {
			case <-done:
			case <-ctx.Done():
				t.Fatal("background work did not finish")
			}
			if turn.Err() == nil {
				t.Fatal("turn was never canceled")
			}
			if err := joinErr(); err != nil || a.Snapshot(owner).UnresolvedWork != 0 || len(a.Snapshot(owner).Tickets) != 0 {
				t.Errorf("release blocked: join=%v ticket=%+v", err, ticket.Diagnostic())
			}

			// The accounting above must match what is actually stored.
			info, err := s.Get(ctx, "c")
			must(err)
			state, err := s.GetCompaction(ctx, "c")
			must(err)
			_, usage, err := s.GetContextUsage(ctx, "c")
			must(err)
			started := !tc.inference
			if got := info.Recap == "saved"; got != (started && !tc.compaction) {
				t.Errorf("recap stored = %v", got)
			}
			// The title save only starts if the turn is still live after the recap.
			if got := info.Title == "saved"; got != (tc.name == "title-commit") {
				t.Errorf("title stored = %v", got)
			}
			if got := state.FrozenThrough > 0; got != (started && tc.compaction) {
				t.Errorf("checkpoint stored = %v", got)
			}
			// Usage describes the stored checkpoint, so it follows that save.
			if usage != (started && tc.compaction) {
				t.Errorf("usage stored = %v", usage)
			}
		})
	}
}

// Finishing a started save must not turn a missing acknowledgement into proof.
func TestBackgroundSaveLostAckStillBlocks(t *testing.T) {
	ctx, stop := context.WithTimeout(t.Context(), 10*time.Second)
	defer stop()
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	path := filepath.Join(t.TempDir(), "test.db")
	must(conversation.PrepareCoexistence(ctx, path))
	s, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
	must(err)
	defer s.Close()
	lease, err := conversation.AcquireOwnership(ctx, s, "c", "host")
	must(err)
	defer lease.Close()
	seed := conversation.WithOwnership(ctx, lease)
	must(s.EnsureConversation(seed, "c", "", ""))
	must(s.Append(seed, conversation.Turn{ConversationID: "c", Role: "user", Content: "question"}))
	a := broker.NewAdmission("host")
	owner := broker.Owner{Conversation: "c", Host: "host", Epoch: lease.Epoch()}
	must(a.RegisterOwner(owner))
	turn, endTurn := context.WithCancel(ctx)
	defer endTurn()
	g := recap.New(s, func(context.Context, string) (string, error) { return "saved", nil }, 0, 10)
	defer g.Close(context.Background())
	lost := errors.New("lost commit ack")
	w, err := g.ScheduleScoped(turn, owner, func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
		ticket, err := a.AdmitWork(o, k)
		return conversation.WithLostCheckpointAckForTest(conversation.WithOwnership(ctx, lease), endTurn, lost), ticket, err
	}, persistence.BindScopedRecap)
	must(err)
	select {
	case <-w.Done:
	case <-ctx.Done():
		t.Fatal("recap did not finish")
	}
	if d := w.Ticket.Diagnostic(); !errors.Is(w.Err, lost) || w.JoinErr == nil || !d.Unresolved || d.Scope.UnknownWrites != 1 {
		t.Fatalf("unknown save must keep blocking: err=%v join=%v ticket=%+v", w.Err, w.JoinErr, d)
	}
}
