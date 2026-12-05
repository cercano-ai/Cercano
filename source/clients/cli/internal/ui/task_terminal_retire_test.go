package ui

import (
	"testing"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
)

// Regression probe for "completed subagent tabs no longer auto-close": an
// independent (host-owned) task child that reaches `completed` while no parent
// turn is running must retire its own tab on the terminal snapshot — the same
// eager retirement dispatch sub-agents already get on their own "done" event.
func deliverTaskEvent(m Model, event *proto.TaskSubscriptionEvent) {
	p := &m
	p.applyTaskSubscription(taskSubscriptionMsg{
		parent:     m.convID,
		generation: m.taskSubscriptionGeneration,
		update:     agentclient.TaskUpdate{Event: event},
	})
}

func taskSnapshot(taskID, childID, status string) *proto.TaskSubscriptionEvent {
	return &proto.TaskSubscriptionEvent{Payload: &proto.TaskSubscriptionEvent_Task{Task: &proto.TaskLifecycleSnapshot{
		TaskId: taskID, ChildId: childID, Status: status, Task: "work",
	}}}
}

func TestTaskCompletionRetiresOwnTab(t *testing.T) {
	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.convID = "owner"
	m.ensureTaskSubscription()

	deliverTaskEvent(m, taskSnapshot("task", "child", "running"))
	if tab := m.chatTabs.tabs["child"]; tab == nil || tab.done {
		t.Fatalf("running task tab missing or already terminal: %+v", m.chatTabs.tabs["child"])
	}
	// Parent turn is idle; the task finishes on its own.
	deliverTaskEvent(m, taskSnapshot("task", "child", "completed"))
	if m.chatTabs.tabs["child"] != nil {
		t.Fatalf("completed task tab retained instead of retiring: %+v", m.chatTabs.tabs["child"])
	}
	for _, id := range m.chatTabs.order {
		if id == "child" {
			t.Fatal("completed task id left in tab strip order")
		}
	}
	if m.chatTabs.active == "child" {
		t.Fatal("active tab left pointing at retired tab")
	}
}

func TestTaskFailureRetiresOffscreenTab(t *testing.T) {
	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.convID = "owner"
	m.ensureTaskSubscription()

	deliverTaskEvent(m, taskSnapshot("task", "child", "running"))
	// The user stays on main; the task fails out of sight.
	deliverTaskEvent(m, taskSnapshot("task", "child", "failed"))
	if m.chatTabs.tabs["child"] != nil {
		t.Fatal("off-screen failed task tab must retire on the failure event")
	}
	for _, id := range m.chatTabs.order {
		if id == "child" {
			t.Fatal("off-screen failed task id left in tab strip order")
		}
	}
	if m.chatTabs.active != mainChatTabID {
		t.Fatalf("active tab = %q, want main after failure retire", m.chatTabs.active)
	}
}

func TestTaskFailureOnScreenKeepsTabUntilExplicitClose(t *testing.T) {
	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.convID = "owner"
	m.ensureTaskSubscription()

	deliverTaskEvent(m, taskSnapshot("task", "child", "running"))
	// The user is reading the tab when the task fails.
	m.switchChatTab("child")
	failed := taskSnapshot("task", "child", "failed")
	failed.GetTask().Error = "routing fixture refused to start"
	deliverTaskEvent(m, failed)

	tab := m.chatTabs.tabs["child"]
	if tab == nil || !tab.done || !tab.errored || !tab.postMortem {
		t.Fatalf("watched failed task tab should linger for post-mortem: %+v", tab)
	}
	// Navigating away and a later turn-start sweep must not close it.
	m.switchChatTab(mainChatTabID)
	m.cleanupFinishedSubAgentTabs()
	if m.chatTabs.tabs["child"] == nil {
		t.Fatal("post-mortem task tab must survive navigation and sweep")
	}
	// Only an explicit close removes it.
	if !m.closeSubAgentTab("child") {
		t.Fatal("explicit close of post-mortem task tab failed")
	}
	if m.chatTabs.tabs["child"] != nil {
		t.Fatal("post-mortem task tab must be gone after explicit close")
	}
}

func TestRestoredCompletedTaskTabNotRetired(t *testing.T) {
	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.convID = "owner"
	m.ensureTaskSubscription()

	// Simulate a deliberately restored (reopened) task tab.
	m.ensureSubAgentTab("child", "", "", nil)
	restored := m.chatTabs.tabs["child"]
	restored.restored = true
	restored.applyTaskLifecycle("task", "running")
	deliverTaskEvent(m, taskSnapshot("task", "child", "completed"))
	if m.chatTabs.tabs["child"] == nil {
		t.Fatal("restored completed task tab was retired; restored tabs must be spared")
	}
	if tab := m.chatTabs.tabs["child"]; tab != nil && !tab.done {
		t.Fatal("restored tab should still reflect terminal status")
	}
}

func TestTaskBudgetDenialClosesLiveTab(t *testing.T) {
	for _, tc := range []struct {
		name                         string
		denied, restored, wantClosed bool
	}{
		{name: "denial", denied: true, wantClosed: true},
		{name: "unrelated_failure_with_same_error"},
		{name: "restored_denial", denied: true, restored: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			m := New(nil, false)
			m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
			m.convID = "owner"
			m.ensureTaskSubscription()
			deliver := func(event *proto.TaskSubscriptionEvent) {
				m = send(t, m, taskSubscriptionMsg{parent: m.convID, generation: m.taskSubscriptionGeneration,
					update: agentclient.TaskUpdate{Event: event}})
			}
			deliver(taskSnapshot("task", "child", "safe_paused"))
			tab := m.chatTabs.tabs["child"]
			if tab == nil || tab.done || tab.errored || tab.taskStatus != "safe_paused" {
				t.Fatalf("paused child must remain visible: %+v", tab)
			}
			tab.restored = tc.restored
			m.switchChatTab("child")
			failed := taskSnapshot("task", "child", "failed")
			failed.GetTask().Error = "budget extension declined; partial work retained"
			failed.GetTask().BudgetDenied = tc.denied
			deliver(failed)
			if !tc.wantClosed {
				if tab := m.chatTabs.tabs["child"]; tab == nil || !tab.done || !tab.errored {
					t.Fatalf("failed child must remain visible for review: %+v", tab)
				}
				return
			}
			if m.chatTabs.tabs["child"] != nil || len(m.chatTabs.order) != 1 || m.chatTabs.active != mainChatTabID {
				t.Fatal("explicitly denied live child did not close and return focus to main")
			}
			deliver(failed)
			if m.chatTabs.tabs["child"] != nil {
				t.Fatal("late snapshot resurrected dismissed child")
			}
		})
	}
}
