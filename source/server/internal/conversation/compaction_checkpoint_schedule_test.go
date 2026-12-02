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
)

func TestOwnedVerifiedCheckpoint(t *testing.T) {
	testVerifiedCheckpoint(t, false)
}

func TestScopedVerifiedCheckpoint(t *testing.T) {
	testVerifiedCheckpoint(t, true)
}

func testVerifiedCheckpoint(t *testing.T, scoped bool) {
	t.Helper()
	for _, independent := range []bool{false, true} {
		t.Run(fmt.Sprintf("independent=%v", independent), func(t *testing.T) {
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			path := filepath.Join(t.TempDir(), "test.db")
			must := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			must(conversation.PrepareCoexistence(ctx, path))
			s, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
			must(err)
			defer s.Close()
			cap, err := conversation.AcquireOwnership(ctx, s, "c", "host")
			must(err)
			defer cap.Close()
			owned := conversation.WithOwnership(ctx, cap)
			must(s.EnsureConversation(owned, "c", "", ""))
			for i := 0; i < 12; i++ {
				must(s.Append(owned, conversation.Turn{ID: fmt.Sprint(i), ConversationID: "c", Role: "user", Content: strings.Repeat("context evidence ", 500), CreatedAt: time.Unix(int64(i+100), 0)}))
			}
			var extra error
			g := compactiongen.New(s, func(ctx context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
				if independent && extra == nil {
					extra = s.SaveContextUsage(context.Background(), conversation.ContextUsage{ConversationID: "c", TokensUsed: 8})
					persistence.ReportWriteFailure(ctx, extra)
				}
				return compaction.StructuredSummary{Goal: "g"}, nil
			}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), 0)
			g.SetEnabled(true)
			defer g.Close(context.Background())
			a := broker.NewAdmission("host")
			o := broker.Owner{Conversation: "c", Host: "host", Epoch: cap.Epoch()}
			must(a.RegisterOwner(o))
			lost := errors.New("lost commit ack")
			writes := 0
			begin := func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
				ticket, err := a.AdmitWork(o, k)
				ctx, cancelSave := context.WithCancel(conversation.WithOwnership(ctx, cap))
				return conversation.WithLostCheckpointAckForTest(ctx, func() { writes++; cancelSave() }, lost), ticket, err
			}
			var w *compactiongen.ScheduledWork
			if scoped {
				w, err = g.ScheduleScoped(ctx, o, begin, persistence.BindScopedCompaction)
			} else {
				w, err = persistence.ScheduleOwnedCompaction(ctx, g, o, begin)
			}
			must(err)
			select {
			case <-w.Done:
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			if writes != 1 || !errors.Is(w.Err, lost) || (a.Snapshot(o).UnresolvedWork != 0) != independent || (w.JoinErr != nil) != independent {
				t.Fatalf("writes=%d err=%v join=%v snapshot=%+v", writes, w.Err, w.JoinErr, a.Snapshot(o))
			}
			if scoped && independent {
				tickets := a.Snapshot(o).Tickets
				if len(tickets) != 1 || !tickets[0].Scope.Sealed || tickets[0].Scope.UnknownWrites != 1 {
					t.Fatalf("one independent callback must survive checkpoint proof: %+v", tickets)
				}
			}
			if independent && (extra == nil || !errors.Is(w.JoinErr, extra)) {
				t.Fatalf("lost independent error: %v", w.JoinErr)
			}
			if !independent && w.Ticket.Diagnostic().FirstFailure.Mutation != broker.MutationVerified {
				t.Fatal(w.Ticket.Diagnostic())
			}
		})
	}
}
