package conversation

import (
	"encoding/json"
	"fmt"
	"reflect"
	"strings"
	"testing"
	"time"
	"unicode/utf8"
)

func TestRecentTaskMessagesRedactsAndBoundsSavedTurns(t *testing.T) {
	ctx := t.Context()
	st, err := Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	must(st.EnsureConversation(ctx, "parent", "", "fixture"))
	must(st.EnsureSubagentConversation(ctx, "child", "parent", "", "fixture", nil))
	tasks := st.(TaskStore)
	must(tasks.InitTasks(ctx))
	must(tasks.InsertTask(ctx, TaskRecord{ID: "task", ParentID: "parent", ChildID: "child", Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}))
	reader := st.(TaskMessageStore)
	read := func() ([]SavedTaskMessage, bool) {
		t.Helper()
		got, truncated, found, err := reader.RecentTaskMessages(ctx, "parent", "task", "child")
		if err != nil || !found {
			t.Fatalf("read: found=%v err=%v", found, err)
		}
		return got, truncated
	}
	if got, truncated := read(); len(got) != 0 || truncated {
		t.Fatalf("empty child: %v, truncated=%v", got, truncated)
	}
	appendTurn := func(role, blocks string) {
		t.Helper()
		// Use an identical timestamp to exercise rowid tie-breaking.
		must(st.Append(ctx, Turn{ConversationID: "child", Role: role, Content: "flat secret", BlocksJSON: blocks, CreatedAt: time.Unix(1500, 0)}))
	}
	appendTurn("user", `[{"type":"text","text":"question"},{"type":"tool_result","content":[{"type":"text","text":"nested secret"}],"text":"result secret"}]`)
	appendTurn("assistant", `[{"type":"reasoning","text":"reasoning secret","reasoning_data":"opaque secret"},{"type":"text","text":"answer"},{"type":"tool_use","name":"secret tool","input":{"key":"input secret"},"text":"call secret"},{"type":"image","text":"image secret"}]`)
	appendTurn("system", `[{"type":"text","text":"system secret"}]`)
	appendTurn("assistant", "")
	appendTurn("user", `{"type":"text","text":"not an array"}`)
	appendTurn("assistant", `[{"type":"text","text":"broken secret"}`)
	appendTurn("assistant", `[{"type":"text","text":"mixed secret","input":{}},{"type":"text","text":"mixed reasoning","reasoning_data":"secret"},{"type":"text","Text":"wrong case"},{"type":"text","type":"tool_use","text":"duplicate type"},{"type":"text","text":"first","text":"second"},{"type":"text","text":{"text":"nested secret"}},{"type":"unknown","text":"unknown secret"},{"type":"tool_result","content":"wrong role"}]`)
	want := []SavedTaskMessage{{"user", "question"}, {"assistant", "answer"}}
	if got, truncated := read(); !reflect.DeepEqual(got, want) || truncated {
		t.Fatalf("filtered messages: %#v, truncated=%v; want %#v", got, truncated, want)
	}

	for i := 0; i < taskMessageWindow+2; i++ {
		appendTurn("user", fmt.Sprintf(`[{"type":"text","text":"turn %d"}]`, i))
	}
	if got, truncated := read(); !truncated || len(got) != taskMessageWindow || got[0].Text != "turn 2" || got[len(got)-1].Text != fmt.Sprintf("turn %d", taskMessageWindow+1) {
		t.Fatalf("recent window: %#v, truncated=%v", got, truncated)
	}

	clip := strings.Repeat("€", taskMessageTextBytes/3)
	longJSON, err := json.Marshal(clip + "€")
	must(err)
	appendTurn("assistant", `[{"type":"text","text":`+string(longJSON)+`}]`)
	appendTurn("assistant", `[{"type":"text","text":"`+strings.Repeat("x", taskMessageSourceBytes)+`"}]`)
	got, truncated := read()
	if !truncated || len(got) != taskMessageWindow || got[len(got)-2].Text != clip || !utf8.ValidString(got[len(got)-2].Text) || got[len(got)-1].Text != oversizedTaskMessage {
		t.Fatalf("byte limits: count=%d truncated=%v", len(got), truncated)
	}
}

func TestRecentTaskMessagesOmitsToolOnlyTurns(t *testing.T) {
	ctx := t.Context()
	st, err := Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	must := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	must(st.EnsureConversation(ctx, "parent", "", "fixture"))
	must(st.EnsureSubagentConversation(ctx, "child", "parent", "", "fixture", nil))
	tasks := st.(TaskStore)
	must(tasks.InitTasks(ctx))
	must(tasks.InsertTask(ctx, TaskRecord{ID: "task", ParentID: "parent", ChildID: "child", Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}))
	read := func() ([]SavedTaskMessage, bool) {
		t.Helper()
		got, truncated, found, err := st.(TaskMessageStore).RecentTaskMessages(ctx, "parent", "task", "child")
		if err != nil || !found {
			t.Fatalf("read: found=%v err=%v", found, err)
		}
		return got, truncated
	}
	appendTurn := func(role, blocks string) {
		t.Helper()
		must(st.Append(ctx, Turn{ConversationID: "child", Role: role, Content: "flat secret", BlocksJSON: blocks, CreatedAt: time.Unix(1500, 0)}))
	}
	toolCall := `[{"type":"tool_use","id":"t1","name":"secret tool","input":{"k":"input secret"}}]`
	toolResult := `[{"type":"tool_result","tool_use_id":"t1","content":"result secret"}]`
	image := `{"type":"image","media_type":"image/png","image_data":"` + strings.Repeat("A", taskMessageSourceBytes) + `"}`

	// Smallest case: a tool-only exchange must not produce rows.
	appendTurn("assistant", toolCall)
	appendTurn("user", toolResult)
	if got, truncated := read(); len(got) != 0 || truncated {
		t.Fatalf("tool-only turns: %#v truncated=%v", got, truncated)
	}

	appendTurn("user", `[{"type":"text","text":"[Tool call omitted]"},{"type":"text","text":"[Tool result omitted]"}]`)
	appendTurn("assistant", `[{"type":"text","text":"answer"},{"type":"tool_use","id":"t2","name":"secret tool","input":{}}]`)
	appendTurn("user", `[{"type":"tool_result","tool_use_id":"t2","content":"result secret"},{"type":"text","text":"follow-up"}]`)
	appendTurn("user", `[{"type":"tool_result","tool_use_id":"t3","content":"small"},{"type":"image","media_type":"image/png","image_data":"AAAA"}]`)
	appendTurn("user", `[{"type":"tool_result","tool_use_id":"t4","content":"big"},`+image+`]`)
	appendTurn("user", `[{"type":"text","text":"look"},`+image+`,{"type":"text","type":"tool_use","text":"duplicate secret"},{"type":"text","text":"mixed secret","input":{}}]`)
	appendTurn("assistant", `[{"type":"tool_use","id":"t5","input":"`+strings.Repeat("x", taskMessageSourceBytes)+`"}]`)
	appendTurn("user", `[{"type":"text","text":"small look"},{"type":"image","media_type":"image/png","image_data":"AAAA"}]`)
	// Text beside an image over the source byte limit keeps the existing
	// oversized marker; only turns without text are omitted.
	want := []SavedTaskMessage{{"user", "[Tool call omitted]\n[Tool result omitted]"}, {"assistant", "answer"}, {"user", "follow-up"}, {"user", oversizedTaskMessage}, {"user", "small look"}}
	if got, truncated := read(); !reflect.DeepEqual(got, want) || !truncated {
		t.Fatalf("mixed turns: %#v truncated=%v; want %#v", got, truncated, want)
	}

	// The window counts visible messages; omitted turns never consume it.
	for i := 0; i < taskMessageWindow; i++ {
		appendTurn("assistant", toolCall)
		appendTurn("user", toolResult)
		appendTurn("assistant", fmt.Sprintf(`[{"type":"text","text":"turn %d"},{"type":"tool_use","id":"x","input":{}}]`, i))
	}
	for i := 0; i < 3*taskMessageWindow; i++ {
		appendTurn("user", toolResult)
	}
	got, truncated := read()
	if !truncated || len(got) != taskMessageWindow || got[0].Text != "turn 0" || got[len(got)-1].Text != fmt.Sprintf("turn %d", taskMessageWindow-1) {
		t.Fatalf("window through omitted turns: count=%d truncated=%v first=%v", len(got), truncated, got[0])
	}
}

func TestFilterTaskMessageReportsClipping(t *testing.T) {
	text, clipped := filterTaskMessage("assistant", `[{"type":"text","text":"`+strings.Repeat("a", taskMessageTextBytes)+`b"}]`)
	if !clipped || len(text) != taskMessageTextBytes {
		t.Fatalf("text bytes=%d clipped=%v", len(text), clipped)
	}
}
