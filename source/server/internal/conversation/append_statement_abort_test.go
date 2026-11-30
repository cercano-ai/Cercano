package conversation

import (
	"reflect"
	"strings"
	"testing"
	"time"
)

func TestAppendLateStatementAbortDurableBaseline(t *testing.T) {
	ctx, path, s := ownershipFixture(t)
	const id, host = "append-baseline", "fixture-owner"
	owner := take(t, ctx, s, id, host)
	owned := WithOwnership(ctx, owner)
	mustCoexist(t, s.EnsureConversation(owned, id, "/synthetic", "fixture-model"))
	// Seed history without deriving a title so the later user turn reaches all
	// three Append statements. Use distinct fixed timestamps, not clock timing.
	original := Turn{ID: "original", ConversationID: id, Role: "assistant",
		Content: "original response", BlocksJSON: `[{"type":"text","text":"original response"}]`,
		TokensIn: 3, TokensOut: 5, LatencyMs: 7, CreatedAt: time.Unix(100, 0)}
	mustCoexist(t, s.Append(owned, original))
	candidate := Turn{ID: "rejected", ConversationID: id, Role: "user",
		Content: "Fixture title", CreatedAt: time.Unix(200, 0)}

	reader, err := openCoexistenceDB(path, "ro")
	mustCoexist(t, err)
	defer reader.Close()
	type metadata struct {
		Title, TitleSource, Project, Model string
		StartedAt, LastTurnAt              int64
		Owner, Epoch, State                string
	}
	readDurable := func() (metadata, []Turn) {
		t.Helper()
		var m metadata
		mustCoexist(t, reader.QueryRowContext(ctx, `
			SELECT c.title, c.title_source, c.project_dir, c.model, c.started_at, c.last_turn_at,
			       o.owner, o.epoch, o.state
			FROM conversations c JOIN conversation_ownership o ON o.conversation_id = c.id
			WHERE c.id = ?`, id).Scan(&m.Title, &m.TitleSource, &m.Project, &m.Model,
			&m.StartedAt, &m.LastTurnAt, &m.Owner, &m.Epoch, &m.State))
		rows, err := reader.QueryContext(ctx, `
			SELECT id, conversation_id, role, content, content_json, tokens_in, tokens_out, latency_ms, created_at
			FROM turns WHERE conversation_id = ? ORDER BY created_at, id`, id)
		mustCoexist(t, err)
		defer rows.Close()
		var turns []Turn
		for rows.Next() {
			var turn Turn
			var createdAt int64
			mustCoexist(t, rows.Scan(&turn.ID, &turn.ConversationID, &turn.Role, &turn.Content,
				&turn.BlocksJSON, &turn.TokensIn, &turn.TokensOut, &turn.LatencyMs, &createdAt))
			turn.CreatedAt = time.Unix(createdAt, 0)
			turns = append(turns, turn)
		}
		mustCoexist(t, rows.Err())
		return m, turns
	}
	before, originalTurns := readDurable()
	if before.Title != "" || before.TitleSource != "auto" || before.LastTurnAt != original.CreatedAt.Unix() ||
		before.Owner != host || before.Epoch != owner.Epoch() || before.State != "owned" ||
		!reflect.DeepEqual(originalTurns, []Turn{original}) {
		t.Fatalf("unexpected durable baseline: metadata=%+v turns=%+v", before, originalTurns)
	}

	// ABORT backs out only the title statement. The trigger emits its marker
	// only if the earlier turn insert and last_turn_at update are visible in
	// this same transaction; those writes would survive a subsequent COMMIT.
	_, err = s.db.ExecContext(ctx, `
		CREATE TRIGGER reject_append_title AFTER UPDATE OF title ON conversations
		WHEN NEW.id = 'append-baseline' AND EXISTS (
			SELECT 1 FROM turns WHERE id = 'rejected' AND conversation_id = NEW.id
			AND created_at = NEW.last_turn_at AND created_at = 200
		)
		BEGIN SELECT RAISE(ABORT, 'fixture abort after append insert and timestamp update'); END`)
	mustCoexist(t, err)
	err = s.Append(owned, candidate)
	if err == nil || !strings.Contains(err.Error(), "fixture abort after append insert and timestamp update") {
		t.Fatalf("Append did not reach the injected late statement error: %v", err)
	}
	// Read committed state, not the writer's transaction. This inspection does
	// not observe the return value of Append's deferred Rollback.
	after, afterTurns := readDurable()
	if after != before || !reflect.DeepEqual(afterTurns, originalTurns) {
		t.Fatalf("durable state changed after abort: metadata=%+v turns=%+v; want metadata=%+v turns=%+v",
			after, afterTurns, before, originalTurns)
	}

	// Positive control: same owner/epoch and write shape, no fault, fresh ID.
	_, err = s.db.ExecContext(ctx, `DROP TRIGGER reject_append_title`)
	mustCoexist(t, err)
	control := candidate
	control.ID = "control"
	mustCoexist(t, s.Append(owned, control))
	want := before
	want.Title = "Fixture title"
	want.LastTurnAt = control.CreatedAt.Unix()
	committed, committedTurns := readDurable()
	if committed != want || !reflect.DeepEqual(committedTurns, []Turn{original, control}) {
		t.Fatalf("unexpected control state: metadata=%+v turns=%+v; want metadata=%+v turns=%+v",
			committed, committedTurns, want, []Turn{original, control})
	}
}
