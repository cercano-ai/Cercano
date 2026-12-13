package ui

import (
	"context"
	"net"
	"testing"
	"time"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
	"google.golang.org/grpc"
)

func TestTaskLifecycleHelper(t *testing.T) {
	for _, tc := range []struct {
		status       string
		done, failed bool
	}{
		{"accepted", false, false}, {"running", false, false}, {"safe_paused", false, false}, {"completed", true, false}, {"failed", true, true}, {"stopped", true, false}, {"interrupted", true, false}, {"unknown", false, false},
	} {
		t.Run(tc.status, func(t *testing.T) {
			tab := &chatTab{}
			if tc.status == "safe_paused" {
				// Authoritative pause clears transcript-inferred terminal/error state.
				tab.done, tab.errored = true, true
			}
			if !tab.applyTaskLifecycle("task", tc.status) {
				t.Fatal("metadata not applied")
			}
			if tab.done != tc.done || tab.errored != tc.failed {
				t.Fatalf("done=%v error=%v", tab.done, tab.errored)
			}
			if tab.applyTaskLifecycle("task", tc.status) {
				t.Fatal("identical metadata should be a no-op")
			}
		})
	}
	tab := &chatTab{}
	if tab.applyTaskLifecycle("", "") || tab.done {
		t.Fatal("absent metadata changed legacy tab")
	}
}

func TestTaskTerminalStatusClearsStreaming(t *testing.T) {
	for _, terminal := range []string{"completed", "failed", "stopped", "interrupted"} {
		t.Run(terminal, func(t *testing.T) {
			m := New(nil, false)
			m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
			m.applySubAgentEvent(subAgentEventMsg{id: "child", kind: "started"})
			tab := m.chatTabs.tabs["child"]
			for _, status := range []string{"safe_paused", "running", terminal} {
				tab.view.Apply(chatAssistantDeltaMsg{token: "partial"})
				tab.view.SetStreaming(true)
				tab.applyTaskLifecycle("task", status)
				if status == "running" {
					continue
				}
				if tab.view.streaming || (tab.view.lastAssistantEntry() != nil && tab.view.lastAssistantEntry().Streaming) {
					t.Fatalf("%s retained streaming spinner", status)
				}
				if tab.done != (status == terminal) || tab.errored != (status == "failed") {
					t.Fatalf("%s: done=%v error=%v", status, tab.done, tab.errored)
				}
			}
		})
	}
}

func TestFinishStaleSubAgentTabsSkipsTaskOwned(t *testing.T) {
	for _, notice := range []bool{false, true} {
		m := New(nil, false)
		m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
		m.streaming = true
		m.cancelStream = func() {}
		for _, id := range []string{"owned", "legacy"} {
			m.applySubAgentEvent(subAgentEventMsg{id: id, kind: "started"})
			m.applySubAgentEvent(subAgentEventMsg{id: id, kind: "token", inner: chatAssistantDeltaMsg{token: "partial"}})
		}
		owned := m.chatTabs.tabs["owned"]
		owned.applyTaskLifecycle("task", "running")
		m.cancelCurrentStreamWithNotice(notice)
		if owned.done || owned.errored || !owned.view.streaming {
			t.Fatalf("parent ending notice=%v changed owned child", notice)
		}
		if legacy := m.chatTabs.tabs["legacy"]; legacy != nil && !legacy.done {
			t.Fatalf("parent ending notice=%v left legacy child live", notice)
		}
	}
}

type taskResumeServer struct {
	proto.UnimplementedAgentServer
	dismissed chan string
}

func (*taskResumeServer) ListSubAgents(context.Context, *proto.ListSubAgentsRequest) (*proto.ListSubAgentsResponse, error) {
	return &proto.ListSubAgentsResponse{Subagents: []*proto.SubAgentConversation{
		{Id: "prompt-only", ParentId: "owner"},
		{Id: "running", ParentId: "owner", TaskId: "task-running", TaskStatus: "running"},
		{Id: "completed", ParentId: "owner", TaskId: "task-completed", TaskStatus: "completed"},
		{Id: "failed", ParentId: "owner", TaskId: "task-failed", TaskStatus: "failed"},
		{Id: "unknown", ParentId: "owner", TaskId: "task-unknown", TaskStatus: "future-status"},
		{Id: "legacy", ParentId: "owner"},
		{Id: "legacy-result", ParentId: "owner"},
	}}, nil
}
func (*taskResumeServer) ResumeConversation(_ context.Context, req *proto.ResumeConversationRequest) (*proto.ResumeConversationResponse, error) {
	var turns []*proto.PersistedTurn
	switch req.GetConversationId() {
	case "prompt-only", "completed", "running", "legacy-result":
		turns = append(turns, &proto.PersistedTurn{Role: "user", Content: "Read only the synthetic candidate."})
	}
	if req.GetConversationId() == "legacy-result" {
		turns = append(turns, &proto.PersistedTurn{Role: "assistant", Content: "Review findings."})
	}
	return &proto.ResumeConversationResponse{Turns: turns}, nil
}
func (s *taskResumeServer) DismissSubAgent(ctx context.Context, req *proto.DismissSubAgentRequest) (*proto.DismissSubAgentResponse, error) {
	select {
	case s.dismissed <- req.GetConversationId():
		return &proto.DismissSubAgentResponse{}, nil
	case <-ctx.Done():
		return nil, ctx.Err()
	}
}

func TestRestoreSubAgentTabsWithTaskMetadata(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	fixture := &taskResumeServer{dismissed: make(chan string, 7)}
	proto.RegisterAgentServer(server, fixture)
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	client, err := agentclient.DialExisting(ctx, listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	m := New(nil, false)
	m = send(t, m, tea.WindowSizeMsg{Width: 80, Height: 24})
	m.agent = client
	m.restoreSubAgentTabs(ctx, "owner")
	for _, id := range []string{"running", "unknown"} {
		tab := m.chatTabs.tabs[id]
		if tab == nil || tab.done || tab.taskID != "task-"+id {
			t.Fatalf("live task %s lost or marked terminal: %+v", id, tab)
		}
	}
	// Terminal task-owned children are skipped on restore: their history stays
	// server-side, no tab is opened automatically, and resume must not fabricate
	// visibility dismissals for them.
	for _, id := range []string{"completed", "failed"} {
		if tab := m.chatTabs.tabs[id]; tab != nil {
			t.Fatalf("terminal task-owned child %s must not be restored as a tab", id)
		}
	}
	if tab := m.chatTabs.tabs["legacy-result"]; tab == nil || !tab.done || !tab.restored {
		t.Fatalf("legacy transcript with results must still restore: %+v", tab)
	}
	if m.chatTabs.tabs["legacy"] != nil {
		t.Fatal("empty legacy transcript was not dismissed")
	}
	if m.switchChatTab("prompt-only") {
		m.cleanupFinishedSubAgentTabs()
		tab := m.chatTabs.tabs["prompt-only"]
		if tab == nil {
			t.Fatal("prompt-only legacy transcript flashed before cleanup")
		}
		t.Fatalf("prompt-only legacy transcript restored and selectable: done=%v restored=%v working=%v entries=%d",
			tab.done, tab.restored, tab.isWorkingAgent(), len(tab.view.Entries()))
	}
	if got := len(fixture.dismissed); got != 2 {
		t.Fatalf("dismissed %d tabs, want only the two stale legacy tabs", got)
	}
	if first, second := <-fixture.dismissed, <-fixture.dismissed; first != "prompt-only" || second != "legacy" {
		t.Fatalf("persisted dismissals = %q, %q; want prompt-only, legacy", first, second)
	}
}

// taskResumeServer uses only in-memory RPC fixtures, never host credentials.
func (*taskResumeServer) GetCredentialPolicy(context.Context, *proto.GetCredentialPolicyRequest) (*proto.GetCredentialPolicyResponse, error) {
	return &proto.GetCredentialPolicyResponse{CredentialsDisabled: true}, nil
}
