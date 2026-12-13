package conversation

import (
	"context"
	"encoding/json"
	"path/filepath"
	"strings"
	"testing"
)

func TestTaskProgressPageIndexedAccessAndSemantics(t *testing.T) {
	ctx := context.Background()
	s, err := Open(filepath.Join(t.TempDir(), "progress.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	db := s.(*sqliteStore)
	tasks := s.(TaskStore)
	if err := tasks.InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	for _, record := range []TaskRecord{
		{ID: "top", ParentID: "root", ChildID: "child", Status: "accepted"},
		{ID: "leaf", ParentID: "child", ChildID: "grandchild", Status: "accepted"},
		{ID: "private-task", ParentID: "elsewhere", ChildID: "private", Status: "accepted"},
	} {
		if err := tasks.InsertTask(ctx, record); err != nil {
			t.Fatal(err)
		}
	}
	for _, id := range []string{"child", "grandchild", "private"} {
		if err := s.EnsureConversation(ctx, id, "", "fixture"); err != nil {
			t.Fatal(err)
		}
	}
	kinds := []string{"dispatch_start", "dispatch_done", "note", "model_response", "tool_call", "tool_result"}
	// 130 eligible even sequences, interleaved with 130 excluded model requests.
	// Paging from zero must yield 2..256, then 258 and 260, regardless of the
	// 512 unrelated events and the event belonging to the ancestor task.
	for i := 1; i <= 2*(TaskSubscriptionPageSize+2); i++ {
		kind := "model_request"
		if i%2 == 0 {
			kind = kinds[(i/2-1)%len(kinds)]
		}
		if _, err := db.db.ExecContext(ctx, `INSERT INTO dispatch_events(conversation_id,seq,kind,iteration,created_at,payload) VALUES('grandchild',?,?,7,100,'{"text":"fixture"}')`, i, kind); err != nil {
			t.Fatal(err)
		}
	}
	if _, err := db.db.ExecContext(ctx, `WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<512) INSERT INTO dispatch_events(conversation_id,seq,kind,iteration,created_at,payload) SELECT 'private',x,'note',1,100,'{}' FROM n`); err != nil {
		t.Fatal(err)
	}
	if _, err := db.db.ExecContext(ctx, `INSERT INTO dispatch_events(conversation_id,seq,kind,iteration,created_at,payload) VALUES('child',1,'note',1,100,'{}')`); err != nil {
		t.Fatal(err)
	}

	t.Run("indexed event range", func(t *testing.T) {
		// Explain the exact production query with the current Go SQLite driver.
		// Do not pin an index name or the rest of the recursive tree's plan.
		rows, err := db.db.QueryContext(ctx, "EXPLAIN QUERY PLAN "+taskProgressPageQuery(TaskReplayPayloadCap), "root", "leaf", 0, TaskSubscriptionPageSize)
		if err != nil {
			t.Fatal(err)
		}
		defer rows.Close()
		indexed := false
		var plan []string
		for rows.Next() {
			var id, parent, unused int
			var detail string
			if err := rows.Scan(&id, &parent, &unused, &detail); err != nil {
				t.Fatal(err)
			}
			plan = append(plan, detail)
			upper := strings.ToUpper(detail)
			if strings.HasPrefix(upper, "SCAN E") {
				t.Errorf("full event scan: %s", detail)
			}
			if strings.HasPrefix(upper, "SEARCH E USING ") && strings.Contains(upper, "INDEX") && strings.Contains(upper, "CONVERSATION_ID=?") && strings.Contains(upper, "SEQ>?") {
				indexed = true
			}
		}
		if err := rows.Err(); err != nil {
			t.Fatal(err)
		}
		if !indexed {
			t.Fatalf("missing indexed event range lookup: %v", plan)
		}
		t.Logf("plan: %v", plan)
	})
	sub := s.(TaskSubscriptionStore)
	checkPage := func(parent string, after int64, count int, first int64) []DispatchEvent {
		t.Helper()
		got, err := sub.TaskProgressPage(ctx, parent, "leaf", after)
		if err != nil {
			t.Fatal(err)
		}
		if len(got) != count {
			t.Fatalf("parent=%s after=%d: got %d events, want %d", parent, after, len(got), count)
		}
		for i, ev := range got {
			seq := first + int64(2*i)
			if ev.ConversationID != "grandchild" || ev.Seq != seq || ev.Kind != kinds[(seq/2-1)%int64(len(kinds))] || ev.Iteration != 7 || ev.Timestamp.Unix() != 100 || ev.PayloadJSON != `{"text":"fixture"}` {
				t.Fatalf("event %d: %+v", i, ev)
			}
		}
		return got
	}
	first := checkPage("root", 0, TaskSubscriptionPageSize, 2)
	second := checkPage("root", first[len(first)-1].Seq, 2, 258)
	checkPage("root", second[len(second)-1].Seq, 0, 0)
	checkPage("root", 255, 3, 256)  // Exclusive cursor, including non-event cursors.
	checkPage("child", 256, 2, 258) // Immediate parent and ancestor both authorize observation.
	for _, tc := range []struct{ parent, id string }{
		{"elsewhere", "leaf"}, {"root", "private-task"}, {"root", "grandchild"}, {"root", "missing"}, {"grandchild", "leaf"},
	} {
		got, err := sub.TaskProgressPage(ctx, tc.parent, tc.id, 0)
		if err != nil || len(got) != 0 {
			t.Fatalf("unauthorized/missing %+v: got=%v err=%v", tc, got, err)
		}
	}
}

// exactJSON builds a {"text":"..."} payload of exactly want bytes.
func exactJSON(t *testing.T, want int) string {
	t.Helper()
	if want < 11 {
		t.Fatalf("fixture payload too small: %d", want)
	}
	p := `{"text":"` + strings.Repeat("x", want-11) + `"}`
	if len(p) != want {
		t.Fatalf("fixture payload built %d bytes, want %d", len(p), want)
	}
	return p
}

// TestTaskProgressPageOversizedPayloadNotice proves the replay projects an
// oversized result into an existing note event — same seq and iteration, kind
// 'note', a saved-intact notice with the original kind and byte size — without
// disturbing the boundary event at the cap, the following events, or the stored
// rows. A small fixture cap exercises the projection cheaply; production uses
// TaskReplayPayloadCap.
func TestTaskProgressPageOversizedPayloadNotice(t *testing.T) {
	ctx := context.Background()
	s, err := Open(filepath.Join(t.TempDir(), "notice.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	db := s.(*sqliteStore)
	if err := s.(TaskStore).InitTasks(ctx); err != nil {
		t.Fatal(err)
	}
	if err := s.(TaskStore).InsertTask(ctx, TaskRecord{ID: "leaf", ParentID: "root", ChildID: "child", Status: "accepted"}); err != nil {
		t.Fatal(err)
	}
	if err := s.EnsureConversation(ctx, "child", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	const cap = int64(64)
	rows := []struct {
		seq     int64
		kind    string
		payload string
	}{
		{1, "tool_result", `{"text":"tiny"}`},   // normal: passes through unchanged
		{2, "tool_result", exactJSON(t, 64)},    // boundary: at the cap, intact
		{3, "tool_result", exactJSON(t, 65)},    // oversized: replayed as a note
		{4, "tool_call", `{"tool_name":"run"}`}, // next event: unaffected
	}
	for _, r := range rows {
		if _, err := db.db.ExecContext(ctx, `INSERT INTO dispatch_events(conversation_id,seq,kind,iteration,created_at,payload) VALUES('child',?,?,7,100,?)`, r.seq, r.kind, r.payload); err != nil {
			t.Fatal(err)
		}
	}
	got, err := db.taskProgressPage(ctx, cap, "root", "leaf", 0)
	if err != nil {
		t.Fatal(err)
	}
	if len(got) != len(rows) {
		t.Fatalf("got %d events, want %d: %+v", len(got), len(rows), got)
	}
	// Sequences are preserved: no oversized row is dropped, so cursors advance
	// past it and later events stay ordered.
	for i, ev := range got {
		if ev.Seq != rows[i].seq || ev.Iteration != 7 || ev.Timestamp.Unix() != 100 {
			t.Fatalf("event %d identity: %+v", i, ev)
		}
	}
	if got[0].Kind != "tool_result" || got[0].PayloadJSON != rows[0].payload {
		t.Fatalf("normal event changed: %+v", got[0])
	}
	if got[1].Kind != "tool_result" || got[1].PayloadJSON != rows[1].payload {
		t.Fatalf("boundary event at the cap must stay intact: %+v", got[1])
	}
	note := got[2]
	if note.Kind != "note" {
		t.Fatalf("oversized replay must become a note event: %+v", note)
	}
	if note.ConversationID != "child" {
		t.Fatalf("note lost its conversation: %+v", note)
	}
	var decoded struct {
		NoteKind     string `json:"note_kind"`
		OriginalKind string `json:"original_kind"`
		OriginalSize int64  `json:"original_bytes"`
		Text         string `json:"text"`
	}
	if err := json.Unmarshal([]byte(note.PayloadJSON), &decoded); err != nil {
		t.Fatalf("notice payload is not valid JSON %q: %v", note.PayloadJSON, err)
	}
	if decoded.NoteKind != "oversized_result" || decoded.OriginalKind != "tool_result" || decoded.OriginalSize != 65 {
		t.Fatalf("notice lost provenance: %+v", decoded)
	}
	if !strings.Contains(decoded.Text, "Saved intact") || !strings.Contains(decoded.Text, "65 bytes") {
		t.Fatalf("notice text missing saved-intact message: %q", decoded.Text)
	}
	if got[3].Kind != "tool_call" || got[3].PayloadJSON != rows[3].payload {
		t.Fatalf("next event disturbed by the oversized row: %+v", got[3])
	}
	// Paging continues past the note with the same cursor semantics.
	next, err := db.taskProgressPage(ctx, cap, "root", "leaf", note.Seq)
	if err != nil {
		t.Fatal(err)
	}
	if len(next) != 1 || next[0].Seq != 4 {
		t.Fatalf("paging after the note: %+v", next)
	}
	// Stored evidence is untouched: the durable ledger keeps the full payload.
	stored, err := db.ListDispatchEvents(ctx, "child")
	if err != nil {
		t.Fatal(err)
	}
	for i, ev := range stored {
		if ev.Kind != rows[i].kind || ev.PayloadJSON != rows[i].payload {
			t.Fatalf("stored row %d changed: got %+v want kind=%s payload len=%d", i, ev, rows[i].kind, len(rows[i].payload))
		}
	}
}
