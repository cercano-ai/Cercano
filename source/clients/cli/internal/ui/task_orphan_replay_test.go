package ui

import (
	"testing"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
)

// Automatic replay (fresh subscription on resume or reconnect) must never open a
// terminal task tab for a child the client has never seen. Durable history stays
// server-side: no tab, no transient tab that bumps child ordinals, no closed-set
// fence (that set is reserved for explicit dismissals), and no visibility write.
func TestTerminalReplayOpensNoTab(t *testing.T) {
	for _, status := range []string{"completed", "failed", "stopped", "interrupted"} {
		for _, budgetDenied := range []bool{false, true} {
			m := New(nil, false)
			m.convID = "owner"
			m.ensureTaskSubscription()
			m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{
				Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{
					TaskId: "task-child", ChildId: "child", Status: status, Task: "work", Error: "boom", BudgetDenied: budgetDenied,
				}},
			}}})
			if tab := m.chatTabs.tabs["child"]; tab != nil {
				t.Fatalf("%s (budget denied=%v): replay opened a terminal task tab", status, budgetDenied)
			}
			if _, closed := m.chatTabs.closed["child"]; closed {
				t.Fatalf("%s (budget denied=%v): replay fenced the child as explicitly dismissed; the closed set is reserved for user dismissals", status, budgetDenied)
			}
			if m.chatTabs.childCounts[mainChatTabID] != 0 {
				t.Fatalf("%s (budget denied=%v): transient replay tab bumped the child ordinal counter", status, budgetDenied)
			}
			if len(m.chatTabs.order) != 1 {
				t.Fatalf("%s (budget denied=%v): terminal replay changed the tab strip", status, budgetDenied)
			}
		}
	}
}

// The fix must not overreach: a failed child the user was watching keeps its
// live post-mortem tab (never auto-closed, never re-retired by replay), while a
// background failure the user never opened is retired without resurrection.
func TestTerminalReplayPreservesLiveFailedTabRetiresBackground(t *testing.T) {
	m := New(nil, false)
	m.convID = "owner"
	m.ensureTaskSubscription()
	deliver := func(taskID, child, status string) {
		m.applyTaskSubscription(taskSubscriptionMsg{parent: "owner", generation: m.taskSubscriptionGeneration, update: agentclient.TaskUpdate{Event: &proto.TaskSubscriptionEvent{
			Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{TaskId: taskID, ChildId: child, Status: status, Task: "work", Error: "boom"}},
		}}})
	}
	deliver("task-watched", "watched", "running")
	deliver("task-bg", "bg", "running")
	m.chatTabs.active = "watched"
	deliver("task-watched", "watched", "failed")
	deliver("task-bg", "bg", "failed")
	watched := m.chatTabs.tabs["watched"]
	if watched == nil || !watched.postMortem || !watched.done || !watched.errored {
		t.Fatalf("active live failed tab not preserved for post-mortem: %+v", watched)
	}
	if tab := m.chatTabs.tabs["bg"]; tab != nil {
		t.Fatal("background failure not retired")
	}
	// Replayed terminal snapshots must keep the post-mortem tab intact and must
	// not resurrect the retired background child.
	deliver("task-watched", "watched", "failed")
	deliver("task-bg", "bg", "failed")
	if tab := m.chatTabs.tabs["watched"]; tab == nil || !tab.postMortem {
		t.Fatal("terminal replay stripped the live post-mortem tab")
	}
	if tab := m.chatTabs.tabs["bg"]; tab != nil {
		t.Fatal("terminal replay resurrected a retired background failure")
	}
}
