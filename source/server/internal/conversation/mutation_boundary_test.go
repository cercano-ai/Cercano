package conversation

import (
	"context"
	"database/sql"
	"errors"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/chatroute"
)

func TestSQLiteBoundaryRollback(t *testing.T) {
	for _, action := range []string{"ABORT", "ROLLBACK"} {
		t.Run(action, func(t *testing.T) {
			ctx, path, s := ownershipFixture(t)
			ctx = WithOwnership(ctx, take(t, ctx, s, "c", "fixture"))
			mustCoexist(t, s.EnsureConversation(ctx, "c", "", ""))
			reader, err := openCoexistenceDB(path, "ro")
			mustCoexist(t, err)
			defer reader.Close()
			var before, after int64
			mustCoexist(t, reader.QueryRow(`SELECT last_turn_at FROM conversations WHERE id='c'`).Scan(&before))
			// ABORT leaves the transaction open; ROLLBACK ends it inside SQLite,
			// making the subsequent explicit Rollback fail (no active transaction).
			_, err = s.db.Exec(`CREATE TRIGGER reject_timestamp BEFORE UPDATE OF last_turn_at ON conversations BEGIN SELECT RAISE(` + action + `,'fixture timestamp rejected'); END`)
			mustCoexist(t, err)
			var rollbackErr error
			called := false
			ctx = context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{rollback: func(tx *sql.Tx) error {
				called = true
				rollbackErr = tx.Rollback()
				return rollbackErr
			}})
			r := s.AppendResult(ctx, Turn{ID: "candidate", CreatedAt: time.Unix(100, 0), ConversationID: "c", Role: "assistant"})
			want := OutcomeRolledBack
			if action == "ROLLBACK" {
				want = OutcomeUnknown
			}
			if !called || (rollbackErr == nil) != (action == "ABORT") || r.Evidence() != want || r.Err == nil || !strings.Contains(r.Err.Error(), "fixture timestamp rejected") {
				t.Fatalf("result=%+v called=%v rollback=%v", r, called, rollbackErr)
			}
			var turns int
			mustCoexist(t, reader.QueryRow(`SELECT last_turn_at,(SELECT count(*) FROM turns WHERE conversation_id=c.id) FROM conversations c WHERE id='c'`).Scan(&after, &turns))
			if before != after || turns != 0 {
				t.Fatalf("after rollback: timestamp %d -> %d, turns=%d", before, after, turns)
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
	roll := func() StorageResult {
		return s.CreateRolledOverResult(ctx, "new", "", "", "old", Turn{Content: "handoff"})
	}
	checkBoundary(t, roll(), OutcomeCommitted, false)
	checkBoundary(t, roll(), OutcomeRolledBack, true)
	checkBoundary(t, s.CollapseConversationResult(ctx, "new"), OutcomeCommitted, false)
	checkBoundary(t, s.CollapseConversationResult(ctx, "new"), OutcomeUnknown, false)
}

func checkBoundary(t *testing.T, r StorageResult, want MutationEvidence, failed bool) {
	t.Helper()
	if r.Evidence() != want || (r.Err != nil) != failed {
		t.Fatalf("result=%+v, want evidence=%v failed=%v", r, want, failed)
	}
}

func TestSQLiteBoundaryTask(t *testing.T) {
	base, _, s := ownershipFixture(t)
	owner := take(t, base, s, "p", "A")
	ctx := WithOwnership(base, owner)
	task := TaskRecord{ID: "task", ParentID: "p", Status: "accepted"}
	checkBoundary(t, s.InsertTaskResult(ctx, task), OutcomeCommitted, false)
	checkBoundary(t, s.StartTaskResult(ctx, "p", "task"), OutcomeCommitted, false)
	checkBoundary(t, s.StartTaskResult(ctx, "p", "task"), OutcomeUnknown, true)
	checkClaim := func(ok bool, r StorageResult, want bool) {
		t.Helper()
		evidence := OutcomeUnknown
		if want {
			evidence = OutcomeCommitted
		}
		checkBoundary(t, r, evidence, false)
		if ok != want {
			t.Fatalf("claim/pause=%v want %v", ok, want)
		}
	}
	paused := []byte(`{"paused":true}`)
	claimed := []byte(`{"claimed":true}`)
	ok, r := s.CommitSafePauseResult(ctx, "p", "task", nil, paused, []byte(`null`))
	checkClaim(ok, r, true)
	ok, r = s.CommitSafePauseResult(ctx, "p", "task", nil, paused, []byte(`null`))
	checkClaim(ok, r, false)
	task.Status = "completed"
	task.ResultJSON = []byte(`"first"`)
	finish := func(c context.Context, want TaskFinishOutcome, e MutationEvidence, failed bool) {
		t.Helper()
		got, r := s.FinishTaskResult(c, task)
		checkBoundary(t, r, e, failed)
		if got != want {
			t.Fatalf("finish=%+v want %+v", got, want)
		}
	}
	finish(ctx, TaskFinishOutcome{}, OutcomeUnknown, false) // Safe-paused is not terminal and cannot complete.
	ok, r = s.ClaimSafePauseResult(ctx, "p", "task", paused, claimed)
	checkClaim(ok, r, true)
	ok, r = s.ClaimSafePauseResult(ctx, "p", "task", paused, claimed)
	checkClaim(ok, r, false)
	finish(ctx, TaskFinishOutcome{Applied: true}, OutcomeCommitted, false)
	ok, r = s.ClaimTaskWakeResult(ctx, "p", "task")
	checkClaim(ok, r, true)
	ok, r = s.ClaimTaskWakeResult(ctx, "p", "task")
	checkClaim(ok, r, false)
	canceled, cancel := context.WithCancel(ctx)
	cancel()
	refused := s.HandleTaskNotificationResult(canceled, "p", "task")
	checkBoundary(t, refused, OutcomeNotEntered, true)
	if _, ok := refused.Err.(*NotificationWriteRefused); !ok || !errors.Is(refused.Err, context.Canceled) {
		t.Fatalf("pre-entry notification: %+v", refused)
	}
	checkBoundary(t, s.HandleTaskNotificationResult(ctx, "p", "task"), OutcomeCommitted, false)
	task.Status = "failed"
	task.ResultJSON = []byte(`"second"`)
	finish(ctx, TaskFinishOutcome{AlreadyTerminal: true}, OutcomeNoOp, false)
	lost := context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if err := tx.Commit(); err != nil {
			return err
		}
		return errors.New("no acknowledgement")
	}})
	finish(lost, TaskFinishOutcome{}, OutcomeUnknown, true)
	other := WithOwnership(base, take(t, base, s, "other", "B"))
	task.ParentID = "other"
	finish(other, TaskFinishOutcome{}, OutcomeNotEntered, true)
	task.ParentID = "p"
	mustCoexist(t, owner.Release(base))
	take(t, base, s, "p", "B")
	finish(ctx, TaskFinishOutcome{}, OutcomeNotEntered, true)
	got, err := s.GetTask(ctx, "p", "task")
	mustCoexist(t, err)
	if got.Status != "completed" || string(got.ResultJSON) != `"first"` || got.NotificationPending || !got.WakeClaimed {
		t.Fatalf("terminal state changed: %+v", got)
	}
}

func TestSQLiteBoundaryVisibility(t *testing.T) {
	base, _, s := ownershipFixture(t)
	p := take(t, base, s, "p", "A")
	child := take(t, base, s, "child", "B")
	ctx := WithOwnership(base, p)
	checkBoundary(t, s.EnsureConversationResult(ctx, "p", "", ""), OutcomeCommitted, false)
	ensure := func() StorageResult {
		return s.EnsureSubagentConversationResult(WithOwnership(base, p, child), "child", "p", "", "", nil)
	}
	checkBoundary(t, ensure(), OutcomeCommitted, false)
	checkBoundary(t, ensure(), OutcomeUnknown, false)
	v := WithChildVisibilityOwner(ctx, "p")
	checkBoundary(t, s.MarkSubagentDismissedResult(v, "child"), OutcomeCommitted, false)
	checkBoundary(t, s.MarkSubagentOpenResult(v, "child"), OutcomeCommitted, false)
	checkBoundary(t, s.MarkSubagentOpenResult(ctx, "p"), OutcomeUnknown, false)
	checkBoundary(t, s.MarkSubagentDismissedResult(WithChildVisibilityOwner(ctx, "other"), "child"), OutcomeNotEntered, true)
	_, err := s.db.Exec(`CREATE TRIGGER reject_visibility BEFORE UPDATE OF dismissed ON conversations BEGIN SELECT RAISE(ABORT,'visibility rejected'); END`)
	mustCoexist(t, err)
	checkBoundary(t, s.MarkSubagentDismissedResult(v, "child"), OutcomeRolledBack, true)
	mustCoexist(t, p.Release(base))
	checkBoundary(t, s.MarkSubagentDismissedResult(v, "child"), OutcomeNotEntered, true)
}

func TestSQLiteBoundaryCallbacks(t *testing.T) {
	base, _, s := ownershipFixture(t)
	ctx := WithOwnership(base, take(t, base, s, "c", "A"))
	mustCoexist(t, s.EnsureConversation(ctx, "c", "", ""))
	checkBoundary(t, s.SetGeneratedTitleResult(ctx, "c", "generated"), OutcomeCommitted, false)
	checkBoundary(t, s.RenameResult(ctx, "c", "user"), OutcomeCommitted, false)
	userGuard := s.SetGeneratedTitleResult(ctx, "c", "replacement")
	checkBoundary(t, userGuard, OutcomeNoOp, false)
	if d := RequireWrite.Disposition(userGuard); d != WriteFulfilled {
		t.Fatalf("user-title no-op disposition = %v, want WriteFulfilled", d)
	}
	checkBoundary(t, s.UpdateRecapResult(ctx, "c", "recap"), OutcomeCommitted, false)
	checkBoundary(t, s.SetDevWorkDirResult(ctx, "c", "/fixture"), OutcomeCommitted, false)
	checkBoundary(t, s.SaveContextUsageResult(ctx, ContextUsage{ConversationID: "c", Source: "turn"}), OutcomeCommitted, false)
	route := &chatroute.Route{Profile: "fixture", Model: "model"}
	checkBoundary(t, s.SetChatRouteResult(ctx, "missing", route), OutcomeNotEntered, true)
	checkBoundary(t, s.SetChatRouteResult(ctx, "c", route), OutcomeCommitted, false)
	checkBoundary(t, s.SetChatRouteResult(ctx, "c", nil), OutcomeCommitted, false)
	checkBoundary(t, s.SetChatRouteResult(ctx, "c", nil), OutcomeNoOp, false)
	run, r := s.CreateAutonomyRunResult(ctx, AutonomyRun{ConversationID: "c"})
	checkBoundary(t, r, OutcomeCommitted, false)
	checkBoundary(t, s.UpdateAutonomyRunResult(ctx, run), OutcomeCommitted, false)
	run.RunID = "missing"
	checkBoundary(t, s.UpdateAutonomyRunResult(ctx, run), OutcomeNotEntered, true)
	ev := DispatchEvent{ConversationID: "c", Kind: "fixture", Seq: 1, PayloadJSON: "{}"}
	checkBoundary(t, s.AppendDispatchEventResult(ctx, ev), OutcomeCommitted, false)
	dup := s.AppendDispatchEventResult(ctx, ev)
	checkBoundary(t, dup, OutcomeRolledBack, true)
	if !errors.Is(dup.Err, ErrDispatchEventDuplicate) {
		t.Fatal(dup.Err)
	}
	checkBoundary(t, s.AppendResult(ctx, Turn{ID: "turn", Role: "assistant", ConversationID: "c", Content: "fixture", CreatedAt: time.Unix(1, 0)}), OutcomeCommitted, false)
	for _, want := range []int{1, 0} {
		n, r := s.PruneRawBodiesResult(ctx, "c", 2, 2)
		e := OutcomeUnknown
		if want == 1 {
			e = OutcomeCommitted
		}
		checkBoundary(t, r, e, false)
		if n != want {
			t.Fatalf("pruned %d want %d", n, want)
		}
	}
	checkBoundary(t, s.DeleteTurnsResult(ctx, "c", []string{"turn"}), OutcomeCommitted, false)
	checkBoundary(t, s.DeleteTurnsResult(ctx, "c", []string{"turn"}), OutcomeUnknown, false)
	checkBoundary(t, s.DeleteResult(ctx, "c"), OutcomeCommitted, false)
	checkBoundary(t, s.DeleteResult(ctx, "c"), OutcomeUnknown, false)
}

// SQLite can successfully commit the first statement without applying a
// required later statement. Acknowledgement alone is not fulfilment.
func TestSQLiteBoundaryPartialTransaction(t *testing.T) {
	store, err := Open(":memory:")
	mustCoexist(t, err)
	defer store.Close()
	s := store.(*sqliteStore)
	ctx := context.Background()
	mustCoexist(t, s.EnsureConversation(ctx, "old", "", ""))
	_, err = s.db.Exec(`CREATE TRIGGER skip_timestamp BEFORE UPDATE OF last_turn_at ON conversations BEGIN SELECT RAISE(IGNORE); END; CREATE TRIGGER skip_seed BEFORE INSERT ON turns WHEN NEW.conversation_id='new' BEGIN SELECT RAISE(IGNORE); END`)
	mustCoexist(t, err)
	t.Run("append", func(t *testing.T) {
		r := s.AppendResult(ctx, Turn{ConversationID: "old", Role: "assistant", CreatedAt: time.Unix(1, 0)})
		var turns, timestamp int64
		mustCoexist(t, s.db.QueryRow(`SELECT (SELECT count(*) FROM turns WHERE conversation_id='old'), last_turn_at FROM conversations WHERE id='old'`).Scan(&turns, &timestamp))
		if turns != 1 || timestamp == 1 {
			t.Fatalf("turns=%d timestamp=%d", turns, timestamp)
		}
		checkBoundary(t, r, OutcomeUnknown, false)
	})
	t.Run("rollover", func(t *testing.T) {
		r := s.CreateRolledOverResult(ctx, "new", "", "", "old", Turn{})
		var turns int
		mustCoexist(t, s.db.QueryRow(`SELECT (SELECT count(*) FROM turns WHERE conversation_id='new') FROM conversations WHERE id='new'`).Scan(&turns))
		if turns != 0 {
			t.Fatalf("handoff turns=%d", turns)
		}
		checkBoundary(t, r, OutcomeUnknown, false)
	})
}

func TestSQLiteBoundaryConditionalStatements(t *testing.T) {
	store, err := Open(":memory:")
	mustCoexist(t, err)
	defer store.Close()
	s := store.(*sqliteStore)
	ctx := context.Background()
	mustCoexist(t, s.EnsureConversation(ctx, "c", "", ""))
	mustCoexist(t, s.SetChatRoute(ctx, "c", &chatroute.Route{Profile: "p", Model: "m"}))
	_, err = s.db.Exec(`CREATE TRIGGER skip_title BEFORE UPDATE OF title ON conversations BEGIN SELECT RAISE(IGNORE); END;
 CREATE TRIGGER skip_copy BEFORE INSERT ON conversation_chat_routes BEGIN SELECT RAISE(IGNORE); END;
 CREATE TRIGGER skip_delete BEFORE DELETE ON turns BEGIN SELECT RAISE(IGNORE); END;
 CREATE TRIGGER abort_recap BEFORE UPDATE OF recap ON conversations BEGIN SELECT RAISE(ABORT,'fixture'); END;`)
	mustCoexist(t, err)
	checkBoundary(t, s.AppendResult(ctx, Turn{ConversationID: "c", Role: "user", Content: "first"}), OutcomeUnknown, false)
	checkBoundary(t, s.CreateRolledOverResult(ctx, "next", "", "", "c", Turn{}), OutcomeUnknown, false)
	checkBoundary(t, s.SaveCompactionResult(ctx, Compaction{ConversationID: "c"}), OutcomeCommitted, false)
	checkBoundary(t, s.CollapseConversationResult(ctx, "c"), OutcomeUnknown, false)
	checkBoundary(t, s.UpdateRecapResult(ctx, "c", "recap"), OutcomeUnknown, true) // standalone Exec error, no rollback acknowledgement
}
