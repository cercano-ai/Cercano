package ui

import (
	"context"
	"net"
	"strings"
	"sync"
	"testing"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// Record every SDK RPC after credential admission, including any accidental
// hydration or cancellation, and reproduce the real host's child refusal.
func TestActivityVisibilityLocalWithSDK(t *testing.T) {
	t.Setenv("HOME", t.TempDir())
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	var mu sync.Mutex
	var calls []string
	server := grpc.NewServer(grpc.UnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, handler grpc.UnaryHandler) (any, error) {
		if strings.HasSuffix(info.FullMethod, "/GetCredentialPolicy") {
			return handler(ctx, req)
		}
		mu.Lock()
		calls = append(calls, info.FullMethod)
		mu.Unlock()
		return nil, status.Error(codes.PermissionDenied, "unrelated child")
	}))
	proto.RegisterAgentServer(server, &blockedDismissServer{})
	go server.Serve(listener)
	t.Cleanup(server.Stop)
	client, err := agentclient.DialExisting(t.Context(), listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	for _, tool := range []string{"research", "deep_research", "other_tool"} {
		t.Run(tool, func(t *testing.T) {
			m := New(client, false)
			id := "activity:" + tool + ":1"
			m.applySubAgentEvent(subAgentEventMsg{id: id, kind: "started", title: tool})
			m.applySubAgentEvent(subAgentEventMsg{id: id, kind: "progress", text: "working content"})
			original := m.chatTabs.tabs[id]
			entries := len(original.view.Entries())
			if cmd := m.reopenSubAgentTabCmd(id); cmd != nil {
				t.Fatal("activity reopen scheduled hydration")
			}
			if m.chatTabs.tabs[id] != original || len(original.view.Entries()) != entries || m.chatTabs.active != id {
				t.Fatal("reopening visible activity changed content or failed to focus")
			}
			if !m.closeActiveSubAgentTab() || m.chatTabs.tabs[id] != nil || !m.chatTabs.closed[id] || m.chatTabs.active != mainChatTabID || len(m.chatTabs.order) != 1 {
				t.Fatalf("activity not removed locally: %s", m.errMsg)
			}
			m.applySubAgentEvent(subAgentEventMsg{id: id, kind: "progress", text: "late event"})
			m.applySubAgentReopen(subAgentReopenMsg{id: id})
			if m.chatTabs.tabs[id] != nil {
				t.Fatal("late event resurrected activity")
			}
			if cmd := m.reopenSubAgentTabCmd(id); cmd != nil {
				t.Fatal("closed activity scheduled hydration")
			}
			tab := m.chatTabs.tabs[id]
			if tab == nil || m.chatTabs.closed[id] || m.chatTabs.active != id || len(m.chatTabs.order) != 2 {
				t.Fatal("explicit local reopen failed")
			}
			m.applySubAgentEvent(subAgentEventMsg{id: id, kind: "progress", text: "new progress"})
			found := false
			for _, entry := range tab.view.Entries() {
				if strings.Contains(entry.Content, "new progress") {
					found = true
				}
			}
			if !found || m.errMsg != "" {
				t.Fatalf("reopened activity not usable: %s", m.errMsg)
			}
		})
	}
	mu.Lock()
	if len(calls) != 0 {
		t.Errorf("activity issued RPCs: %v", calls)
	}
	mu.Unlock()
	// A real child must still attempt durable writes and preserve local state
	// when authorization refuses either operation.
	m := New(client, false)
	m.ensureSubAgentTab("real-child", "", "", nil)
	if m.closeSubAgentTab("real-child") || m.chatTabs.tabs["real-child"] == nil || !strings.Contains(m.errMsg, "unrelated child") {
		t.Fatal("real-child close bypassed refusal")
	}
	m.chatTabs.closed["closed-child"] = true
	if cmd := m.reopenSubAgentTabCmd("closed-child"); cmd != nil {
		t.Fatal("refused reopen scheduled hydration")
	}
	if !m.chatTabs.closed["closed-child"] || m.chatTabs.tabs["closed-child"] != nil || !strings.Contains(m.errMsg, "unrelated child") {
		t.Fatal("real-child reopen bypassed refusal")
	}
	mu.Lock()
	defer mu.Unlock()
	if len(calls) != 2 || !strings.HasSuffix(calls[0], "/DismissSubAgent") || !strings.HasSuffix(calls[1], "/ReopenSubAgent") {
		t.Fatalf("real-child writes missing: %v", calls)
	}
}
