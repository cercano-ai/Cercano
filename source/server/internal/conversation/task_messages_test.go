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
	want := []SavedTaskMessage{{"user", "question\n[Tool result omitted]"}, {"assistant", "answer\n[Tool call omitted]"}}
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
	appendTurn("assistant", `[{"type":"tool_use","input":"`+strings.Repeat("x", taskMessageSourceBytes)+`"}]`)
	got, truncated := read()
	if !truncated || len(got) != taskMessageWindow || got[len(got)-2].Text != clip || !utf8.ValidString(got[len(got)-2].Text) || got[len(got)-1].Text != oversizedTaskMessage {
		t.Fatalf("byte limits: count=%d truncated=%v", len(got), truncated)
	}
}

func TestFilterTaskMessageReportsClipping(t *testing.T) {
	text, clipped := filterTaskMessage("assistant", `[{"type":"text","text":"`+strings.Repeat("a", taskMessageTextBytes)+`b"}]`)
	if !clipped || len(text) != taskMessageTextBytes {
		t.Fatalf("text bytes=%d clipped=%v", len(text), clipped)
	}
}
