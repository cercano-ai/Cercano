package persistence

import (
	"context"
	"database/sql"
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
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/usage"
)

// Return the actual store error without ReportWriteFailure. Unknown commit
// outcome is simulated AFTER a real committed SQLite write, not by a ticket.
type compactionOutcomeStore struct {
	conversation.Store
	mode           string
	writes         int
	candidate      conversation.Compaction
	canceledAtSave bool
}

func (s *compactionOutcomeStore) SaveCompaction(ctx context.Context, c conversation.Compaction) error {
	s.writes++
	s.candidate = c
	s.canceledAtSave = ctx.Err() != nil
	if s.mode == "ownership" {
		ctx = context.Background()
	}
	if s.mode == "partial_uncertain" {
		// Commit despite caller cancellation, then lose the acknowledgement.
		if err := s.Store.SaveCompaction(context.WithoutCancel(ctx), c); err != nil {
			return err
		}
		return context.Canceled
	}
	err := s.Store.SaveCompaction(ctx, c)
	if s.mode == "partial_unknown" {
		return context.Canceled
	}
	if s.mode == "partial_joined" {
		return errors.Join(err, errors.New("independent uncertain mutation"))
	}
	if err == nil && s.mode == "commit_uncertain" {
		return errors.New("commit acknowledgement lost")
	}
	return err
}

func TestCompactionInferenceAndSQLiteOutcomes(t *testing.T) {
	for _, mode := range []string{"cancel", "provider", "success", "sqlite_abort", "ownership", "commit_uncertain", "cancel_with_write_failure", "partial_cancel", "partial_uncertain", "partial_unknown", "partial_joined", "partial_write_failure"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
			defer cancel()
			path := filepath.Join(t.TempDir(), "history.db")
			if err := conversation.PrepareCoexistence(ctx, path); err != nil {
				t.Fatal(err)
			}
			st, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
			if err != nil {
				t.Fatal(err)
			}
			defer st.Close()
			cap, err := conversation.AcquireOwnership(ctx, st, "c", "host")
			if err != nil {
				t.Fatal(err)
			}
			defer cap.Close()
			owned := conversation.WithOwnership(ctx, cap)
			if err := st.EnsureConversation(owned, "c", "", ""); err != nil {
				t.Fatal(err)
			}
			prior := conversation.Compaction{ConversationID: "c", FrozenThrough: 1, ConsolidatedJSON: `{"goal":"durable prior summary"}`}
			if err := st.SaveCompaction(owned, prior); err != nil {
				t.Fatal(err)
			}
			for i := 0; i < 12; i++ {
				if err := st.Append(owned, conversation.Turn{ID: fmt.Sprint(i), ConversationID: "c", Role: "user", Content: strings.Repeat("context evidence ", 500), CreatedAt: time.Unix(int64(100+i), 0)}); err != nil {
					t.Fatal(err)
				}
			}
			if mode == "sqlite_abort" {
				db, err := sql.Open("sqlite", path)
				if err != nil {
					t.Fatal(err)
				}
				defer db.Close()
				if _, err := db.Exec("CREATE TRIGGER reject_compaction BEFORE INSERT ON conversation_compaction BEGIN SELECT RAISE(ABORT, 'compaction write rejected'); END"); err != nil {
					t.Fatal(err)
				}
			}
			owner := broker.Owner{Conversation: "c", Host: "host", Epoch: cap.Epoch()}
			a := broker.NewAdmission("host")
			if err := a.RegisterOwner(owner); err != nil {
				t.Fatal(err)
			}
			store := &compactionOutcomeStore{Store: st, mode: mode}
			var cancelPass context.CancelFunc
			calls := 0
			var auxiliaryID string
			g := compactiongen.New(store, func(ctx context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
				calls++
				attribution, _ := usage.AttributionFromContext(ctx)
				auxiliaryID = attribution.OperationID
				if strings.HasPrefix(mode, "partial_") && calls == 2 {
					if mode == "partial_write_failure" {
						ReportWriteFailure(ctx, st.SaveContextUsage(context.Background(), conversation.ContextUsage{ConversationID: "c", TokensUsed: 10}))
					}
					cancelPass()
					return compaction.StructuredSummary{}, context.Canceled
				}
				if mode == "cancel_with_write_failure" {
					// Independent real ownership refusal during the inference callback.
					ReportWriteFailure(ctx, st.SaveContextUsage(context.Background(), conversation.ContextUsage{ConversationID: "c", TokensUsed: 10}))
				}
				if mode == "cancel" || mode == "cancel_with_write_failure" {
					return compaction.StructuredSummary{}, context.Canceled
				}
				if mode == "provider" {
					return compaction.StructuredSummary{}, errors.New("provider failed")
				}
				return compaction.StructuredSummary{Goal: "g"}, nil
			}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), 0)
			g.SetAttemptSink(func(usage.AttemptObservation) bool { return true })
			g.SetEnabled(true)
			defer g.Close(context.Background())
			w, err := ScheduleOwnedCompaction(ctx, g, owner, func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
				ctx, cancelPass = context.WithCancel(ctx)
				ticket, err := a.AdmitWork(o, k)
				return conversation.WithOwnership(ctx, cap), ticket, err
			})
			if err != nil {
				t.Fatal(err)
			}
			defer cancelPass()
			select {
			case <-w.Done:
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			fenced := mode != "cancel" && mode != "provider" && mode != "success" && mode != "partial_cancel"
			if (a.Snapshot(owner).UnresolvedWork > 0) != fenced {
				t.Errorf("snapshot=%+v err=%v", a.Snapshot(owner), w.Err)
			}
			d := w.Ticket.Diagnostic()
			if mode != "success" && (auxiliaryID == "" || d.FirstFailure.AuxiliaryOperationID != auxiliaryID) {
				t.Fatalf("lost actual auxiliary identity: %+v", d)
			}
			if mode != "success" {
				phase := broker.PhaseSave
				mutation := broker.MutationAttemptedUncertain
				switch mode {
				case "cancel", "provider":
					phase, mutation = broker.PhaseInference, broker.MutationNeverEntered
				case "partial_cancel":
					mutation = broker.MutationNeverEntered
				case "cancel_with_write_failure", "partial_write_failure":
					phase, mutation = broker.PhasePersistenceCallback, broker.MutationUnknown
				}
				if d.FirstFailure.At.IsZero() || d.FirstFailure.Phase != phase || d.FirstFailure.Mutation != mutation || d.OriginalOwner != owner {
					t.Errorf("mode=%s provenance=%+v", mode, d)
				}
			}

			if mode != "success" && w.Err == nil {
				t.Fatal("lost failure")
			}
			if mode == "success" && w.Err != nil {
				t.Fatal(w.Err)
			}
			state, err := st.GetCompaction(owned, "c")
			if err != nil {
				t.Fatal(err)
			}
			committed := mode == "success" || mode == "commit_uncertain" || mode == "partial_uncertain"
			if (state.FrozenThrough > prior.FrozenThrough) != committed {
				t.Fatalf("durable state=%+v", state)
			}
			if strings.HasPrefix(mode, "partial_") {
				t.Logf("calls=%d saveCalls=%d canceledAtSave=%v priorFrozen=%d candidateFrozen=%d durableFrozen=%d err=%v joinErr=%v", calls, store.writes, store.canceledAtSave, prior.FrozenThrough, store.candidate.FrozenThrough, state.FrozenThrough, w.Err, w.JoinErr)
				if calls != 2 || store.writes != 1 || !store.canceledAtSave || store.candidate.FrozenThrough <= prior.FrozenThrough {
					t.Fatal("partial-progress SaveCompaction boundary not reached")
				}
				if !committed && (state.ConsolidatedJSON != prior.ConsolidatedJSON || state.SegmentSummariesJSON != prior.SegmentSummariesJSON || state.FrozenThrough != prior.FrozenThrough) {
					t.Fatalf("durable prior changed: %+v", state)
				}
				if (w.JoinErr != nil) != fenced {
					t.Errorf("join fence=%v want=%v", w.JoinErr, fenced)
				}
			}
			if mode == "cancel" || mode == "provider" || mode == "cancel_with_write_failure" {
				if state.ConsolidatedJSON != prior.ConsolidatedJSON || state.SegmentSummariesJSON != prior.SegmentSummariesJSON || state.FrozenThrough != prior.FrozenThrough {
					t.Fatalf("prior summary changed: %+v", state)
				}
				if store.writes != 0 {
					t.Fatal("unexpected write attempt")
				}
			}
			_, err = a.CloseOwner(owner, nil)
			if fenced {
				if !errors.Is(err, broker.ErrAdmissionBusy) {
					t.Fatalf("failure released: %v", err)
				}
			} else if err != nil {
				t.Fatal(err)
			}
		})
	}
}
