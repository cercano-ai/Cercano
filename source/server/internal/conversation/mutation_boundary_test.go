package conversation

import (
	"context"
	"database/sql"
	"errors"
	"strings"
	"testing"
)

func TestSQLiteBoundaryRollback(t *testing.T) {
	for _, action := range []string{"ABORT", "ROLLBACK"} {
		t.Run(action, func(t *testing.T) {
			ctx, _, s := ownershipFixture(t)
			ctx = WithOwnership(ctx, take(t, ctx, s, "c", "fixture"))
			mustCoexist(t, s.EnsureConversation(ctx, "c", "", ""))
			// ABORT leaves the transaction open; ROLLBACK ends it inside SQLite,
			// making the subsequent explicit Rollback fail (no active transaction).
			_, err := s.db.Exec(`CREATE TRIGGER reject_timestamp BEFORE UPDATE OF last_turn_at ON conversations BEGIN SELECT RAISE(` + action + `,'fixture timestamp rejected'); END`)
			mustCoexist(t, err)
			var rollbackErr error
			called := false
			ctx = context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{rollback: func(tx *sql.Tx) error {
				called = true
				rollbackErr = tx.Rollback()
				return rollbackErr
			}})
			r := s.AppendResult(ctx, Turn{ID: "candidate", ConversationID: "c", Role: "assistant"})
			want := OutcomeRolledBack
			if action == "ROLLBACK" {
				want = OutcomeUnknown
			}
			if !called || (rollbackErr == nil) != (action == "ABORT") || r.Evidence() != want || r.Err == nil || !strings.Contains(r.Err.Error(), "fixture timestamp rejected") {
				t.Fatalf("result=%+v called=%v rollback=%v", r, called, rollbackErr)
			}
		})
	}
}

func TestSQLiteBoundaryCompaction(t *testing.T) {
	base, path, s := ownershipFixture(t)
	owned := WithOwnership(base, take(t, base, s, "c", "fixture"))
	mustCoexist(t, s.EnsureConversation(owned, "c", "", ""))
	reader, err := openCoexistenceDB(path, "ro")
	mustCoexist(t, err)
	defer reader.Close()
	save := Compaction{ConversationID: "c", FrozenThrough: 41}
	ctx, cancel := context.WithCancel(owned)
	cancel()
	r := s.SaveCompactionResult(ctx, save)
	if _, ok := r.Err.(*CompactionWriteRefused); !ok || !errors.Is(r.Err, context.Canceled) || r.Evidence() != OutcomeNotEntered {
		t.Fatalf("pre-entry: %+v", r)
	}
	ctx, cancel = context.WithCancel(owned)
	defer cancel()
	var commitErr error
	ctx = context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		cancel()
		commitErr = tx.Commit()
		return commitErr
	}})
	r = s.SaveCompactionResult(ctx, save)
	var mutation *MutationError
	if commitErr == nil || !errors.As(r.Err, &mutation) || mutation.Err != commitErr || r.Evidence() != OutcomeUnknown {
		t.Fatalf("cancel before commit: %+v, commit=%v", r, commitErr)
	}
	var n int
	mustCoexist(t, reader.QueryRow(`SELECT count(*) FROM conversation_compaction`).Scan(&n))
	if n != 0 {
		t.Fatalf("unexpected committed saves: %d", n)
	}
	// A refusal nested in another error is not pre-entry proof. Return this
	// exact error in place of the acknowledgement, AFTER a real commit.
	lost := errors.Join(&CompactionWriteRefused{Err: context.Canceled}, errors.New("fixture acknowledgement lost"))
	ctx = context.WithValue(owned, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if err := tx.Commit(); err != nil {
			return err
		}
		return lost
	}})
	r = s.SaveCompactionResult(ctx, save)
	if r.Evidence() != OutcomeUnknown || !errors.As(r.Err, &mutation) || mutation.Err != lost {
		t.Fatalf("lost ack: %+v", r)
	}
	mustCoexist(t, reader.QueryRow(`SELECT frozen_through FROM conversation_compaction WHERE conversation_id='c'`).Scan(&n))
	if n != 41 {
		t.Fatalf("durable boundary=%d", n)
	}
	// A separately acknowledged save does not fulfil the downstream usage write.
	save.FrozenThrough++
	saved := s.SaveCompactionResult(owned, save)
	_, err = s.db.Exec(`CREATE TRIGGER reject_usage BEFORE INSERT ON conversation_context_usage BEGIN SELECT RAISE(ABORT,'usage rejected'); END`)
	mustCoexist(t, err)
	usage := s.SaveContextUsageResult(owned, ContextUsage{ConversationID: "c"})
	if saved.Evidence() != OutcomeCommitted || saved.Err != nil || usage.Evidence() != OutcomeRolledBack || usage.Err == nil || RequireWrite.Disposition(usage) != WritePending {
		t.Fatalf("save=%+v usage=%+v", saved, usage)
	}
}

func TestSQLiteBoundaryStandalone(t *testing.T) {
	store, err := Open(":memory:")
	mustCoexist(t, err)
	defer store.Close()
	s := store.(*sqliteStore)
	ctx := context.Background()
	canceled, cancel := context.WithCancel(ctx)
	cancel()
	r := s.EnsureConversationResult(canceled, "old", "", "")
	if r.Evidence() != OutcomeNotEntered || !IsMutationFailure(r.Err) || !errors.Is(r.Err, context.Canceled) {
		t.Fatalf("legacy wrapper, pre-entry evidence: %+v", r)
	}
	mustCoexist(t, s.EnsureConversation(ctx, "old", "", ""))
	check := func(r StorageResult, want MutationEvidence, failed bool) {
		t.Helper()
		if r.Evidence() != want || (r.Err != nil) != failed {
			t.Fatalf("got %+v, want evidence %v, failed=%t", r, want, failed)
		}
	}
	roll := func() StorageResult {
		return s.CreateRolledOverResult(ctx, "new", "", "", "old", Turn{Content: "handoff"})
	}
	check(roll(), OutcomeCommitted, false)
	check(roll(), OutcomeRolledBack, true)
	check(s.CollapseConversationResult(ctx, "new"), OutcomeCommitted, false)
	check(s.CollapseConversationResult(ctx, "new"), OutcomeUnknown, false)
}
