package ui

import (
	"strings"
	"testing"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
)

func TestTaskSubscriptionProgressSurvivesCancelAndDeduplicates(t *testing.T) {
	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.convID = "owner"
	m.ensureTaskSubscription()
	deliver := func(event *proto.TaskSubscriptionEvent) {
		m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: event}})
	}
	snapshot := func(status string) *proto.TaskSubscriptionEvent {
		return &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task", ChildId: "child", Status: status, Task: "work"}}}
	}
	progress := func(seq int64, text string) *proto.TaskSubscriptionEvent {
		return &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Progress{Progress: &proto.TaskProgressRecord{TaskId: "task", ChildId: "child", Sequence: seq, Kind: "model_response", PayloadJson: `{"blocks":[{"type":"text","text":"` + text + `"}]}`}}}
	}
	deliver(snapshot("running"))
	deliver(progress(1, "before"))
	m.cancelStream = func() {}
	m.streaming = true
	m.cancelCurrentStreamWithNotice(false)
	tab := m.chatTabs.tabs["child"]
	if tab == nil || tab.done {
		t.Fatal("parent cancellation killed task tab")
	}
	deliver(progress(2, "after"))
	count := len(tab.view.entries)
	deliver(progress(2, "after"))
	if len(tab.view.entries) != count {
		t.Fatal("duplicate replay added another entry")
	}
	found := false
	for _, entry := range tab.view.entries {
		if strings.Contains(entry.Content, "after") {
			found = true
		}
	}
	if !found {
		t.Fatal("post-cancellation progress missing")
	}
	deliver(snapshot("completed"))
	if !tab.done || tab.view.streaming {
		t.Fatal("terminal status not applied")
	}
	m.closeSubAgentTab("child")
	deliver(snapshot("completed"))
	deliver(progress(3, "late"))
	if m.chatTabs.tabs["child"] != nil {
		t.Fatal("dismissed tab resurrected")
	}
}
func TestTaskSubscriptionChatSwitchCancelsAndFencesOldEvents(t *testing.T) {
	m := New(nil, false)
	m.convID = "owner"
	m.ensureTaskSubscription()
	oldGeneration := m.taskSubscriptionGeneration
	canceled := false
	m.taskSubscriptionCancel = func() { canceled = true }
	m.convID = "other"
	m.ensureTaskSubscription()
	if !canceled {
		t.Fatal("chat switch retained old subscription")
	}
	event := &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "secret", ChildId: "foreign", Status: "running"}}}
	m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: oldGeneration, update: agentclient.TaskUpdate{Event: event}})
	if m.chatTabs.tabs["foreign"] != nil {
		t.Fatal("old chat update crossed scope")
	}
	// Switching back does not authorize queued events from the earlier subscription.
	m.convID = "owner"
	m.ensureTaskSubscription()
	m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: oldGeneration, update: agentclient.TaskUpdate{Event: event}})
	if m.chatTabs.tabs["foreign"] != nil {
		t.Fatal("stale subscription generation accepted")
	}
}

func TestTaskUpdatesPreserveTypedInput(t *testing.T) {
	m := New(nil, false)
	m.convID = "owner"
	m.ensureTaskSubscription()
	m.input.SetValue("next request still being typed")
	snapshot := &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task", ChildId: "child", Status: "completed"}}}
	m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: snapshot}})
	if m.input.Value() != "next request still being typed" || m.streaming {
		t.Fatal("completion changed input or claimed the main stream")
	}
}

func TestTaskSubscriptionRestoresNestedTitles(t *testing.T) {
	m := New(nil, false)
	m.convID = "owner"
	m.ensureTaskSubscription()
	// Simulate an already populated chat with the next top-level ordinal 35.
	m.ensureChatTabs()
	m.chatTabs.childCounts[mainChatTabID] = 34
	deliver := func(id, child, parent string) {
		m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: id, ChildId: child, ParentId: parent, Status: "running", Task: "work"}}}}})
	}
	deliver("parent-task", "parent-child", "owner")
	deliver("leaf-task", "leaf-child", "parent-child")
	deliver("deep-task", "deep-child", "leaf-child")
	for id, want := range map[string]string{"parent-child": "sub 35", "leaf-child": "sub 35.1", "deep-child": "sub 35.1.1"} {
		tab := m.chatTabs.tabs[id]
		if tab == nil || tab.title != want {
			t.Fatalf("%s: %+v; want %s", id, tab, want)
		}
	}
	deliver("leaf-task", "leaf-child", "parent-child")
	if m.chatTabs.childCounts["parent-child"] != 1 {
		t.Fatal("replayed snapshot changed hierarchy numbering")
	}
}

func TestTaskSubscriptionSafePausedLifecycle(t *testing.T) {
	for _, terminal := range []string{"completed", "failed", "stopped", "interrupted"} {
		t.Run(terminal, func(t *testing.T) {
			m := New(nil, false)
			m = send(t, m, tea.WindowSizeMsg{Width: 100, Height: 30})
			m.convID = "owner"
			m.ensureTaskSubscription()
			deliver := func(event *proto.TaskSubscriptionEvent) {
				m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: event}})
			}
			var seq int64
			var tab *chatTab
			for _, status := range []string{"running", "safe_paused", "running", terminal} {
				deliver(&proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task", ChildId: "child", Status: status}}})
				if current := m.chatTabs.tabs["child"]; current != nil {
					tab = current
				}
				if status == "safe_paused" && m.chatTabs.tabs["child"] == nil {
					t.Fatal("paused tab retired")
				}
				// Durable progress may be replayed after its lifecycle snapshot.
				seq++
				deliver(&proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Progress{Progress: &proto.TaskProgressRecord{TaskId: "task", ChildId: "child", Sequence: seq, Kind: "model_response", PayloadJson: `{"blocks":[{"type":"text","text":"partial"}]}`}}})
				if tab.view.streaming != (status == "running") || tab.done != (status == terminal) || tab.errored != (status == "failed") {
					t.Fatalf("%s: streaming=%v done=%v error=%v", status, tab.view.streaming, tab.done, tab.errored)
				}
				if status == "safe_paused" {
					if m.hasWorkingAgentTabs() || m.chatTabItems()[1].Label != tab.title+" ⌛" {
						t.Fatal("paused tab still working or missing budget label")
					}
				}
				if status == "running" && !m.hasWorkingAgentTabs() {
					t.Fatal("resumed tab not working")
				}
			}
			// Keep the existing dismissal policy: closing the terminal tab
			// retires it, and replayed lifecycle/progress cannot restore it.
			m.closeSubAgentTab("child")
			deliver(&proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: "task", ChildId: "child", Status: terminal}}})
			deliver(&proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Progress{Progress: &proto.TaskProgressRecord{TaskId: "task", ChildId: "child", Sequence: seq + 1, Kind: "model_response", PayloadJson: `{"blocks":[{"type":"text","text":"late"}]}`}}})
			if m.chatTabs.tabs["child"] != nil || m.hasWorkingAgentTabs() {
				t.Fatal("dismissed terminal tab resurrected or kept working")
			}
		})
	}
}

func TestLandingSuiteTabAndOriginatingChat(t *testing.T) {
	m := New(nil, false)
	m.convID = "owner"
	m.ensureTaskSubscription()
	task := &proto.TaskLifecycleSnapshot{TaskId: "suite_123", ChildId: "child", ParentId: "delegate", Task: "Full suite at abc", Status: "running"}
	deliver := func() {
		m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: task}}}})
	}
	m.ensureSubAgentTab("delegate", "owner", "ordinary", nil)
	deliver()
	tab := m.chatTabs.tabs["child"]
	if tab == nil || tab.done || tab.taskID != task.TaskId {
		t.Fatal("no live suite tab")
	}
	if want := "Full Test Suite"; tab.title != want {
		t.Fatalf("suite tab title = %q, want %q", tab.title, want)
	}
	m.chatTabs.active = "child"
	task.Status = "failed"
	task.Error = "Full suite failed at abc: --- FAIL: TestExample; log: abc.log"
	deliver()
	deliver()
	if m.chatTabs.tabs["child"] != nil || m.chatTabs.active != mainChatTabID {
		t.Error("terminal suite tab not closed to main")
	}
	n := 0
	for _, e := range m.mainChat().entries {
		if e.Content == task.Error {
			n++
		}
	}
	if n != 1 {
		t.Fatalf("got %d parent reports after replay", n)
	}
}

func TestSuiteTerminalReplay(t *testing.T) {
	for _, status := range []string{"completed", "stopped", "interrupted", "failed"} {
		t.Run(status, func(t *testing.T) {
			m := New(nil, false)
			m.convID = "root"
			m.ensureTaskSubscription()
			m.resumeBackfilling = true
			task := &proto.TaskLifecycleSnapshot{TaskId: "suite_probe", ChildId: "child", ParentId: "nested", Status: "running"}
			deliver := func() {
				m.applyTaskSubscription(taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: task}}}})
			}
			deliver()
			if m.chatTabs.tabs["child"] == nil {
				t.Fatal("active suite missing")
			}
			task.Status = status
			task.Error = "diagnostic"
			deliver()
			deliver()
			var turns []agentclient.PersistedTurn
			if status == "failed" {
				turns = []agentclient.PersistedTurn{{ID: task.TaskId, Role: "assistant", Content: task.Error}}
			}
			for _, kind := range []agentclient.ResumeViewportEventKind{agentclient.ResumeViewportEventTail, agentclient.ResumeViewportEventBackfillComplete} {
				m, _ = m.applyProgressiveResumeEvent(resumeViewportStreamMsg{gen: m.resumeGen, event: agentclient.ResumeViewportEvent{Kind: kind, Turns: turns}})
			}
			deliver()
			if m.chatTabs.tabs["child"] != nil {
				t.Fatal("terminal suite resurrected")
			}
			n := 0
			for _, e := range m.mainChat().entries {
				if e.Content == task.Error {
					n++
				}
			}
			if n != len(turns) {
				t.Fatalf("main chat reports=%d, want %d", n, len(turns))
			}
		})
	}
}
