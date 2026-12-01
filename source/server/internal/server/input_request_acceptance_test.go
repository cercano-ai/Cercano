package server

import (
	"context"
	"encoding/json"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"

	gproto "google.golang.org/protobuf/proto"
)

func attachForInputAcceptance(t *testing.T, ctx context.Context, c *agentclient.Client, id string) <-chan agentclient.ConversationUpdate {
	t.Helper()
	updates, err := c.AttachConversation(ctx, id)
	if err != nil {
		t.Fatal(err)
	}
	return updates
}

func nextInputAcceptanceUpdate(t *testing.T, ctx context.Context, updates <-chan agentclient.ConversationUpdate) agentclient.ConversationUpdate {
	t.Helper()
	select {
	case <-ctx.Done():
		t.Fatalf("waiting for attachment: %v", ctx.Err())
	case u, ok := <-updates:
		if !ok || u.Err != nil {
			t.Fatalf("attachment closed=%v err=%v", !ok, u.Err)
		}
		return u
	}
	panic("unreachable")
}

func expectInputAcceptanceState(t *testing.T, ctx context.Context, updates <-chan agentclient.ConversationUpdate, want *proto.InputRequestState) {
	t.Helper()
	for {
		u := nextInputAcceptanceUpdate(t, ctx, updates)
		if u.InputRequests == nil {
			continue // Ordinary turn traffic has its own stream cursor.
		}
		if !gproto.Equal(u.InputRequests, want) || u.Response.GetEventSequence() != 0 || u.Message != nil {
			t.Fatalf("attachment state=%v, want %v (turn response=%v, message=%v)", u.InputRequests, want, u.Response, u.Message)
		}
		return
	}
}

func completeInputAcceptanceTurn(t *testing.T, ctx context.Context, client *agentclient.Client, id, text string) {
	t.Helper()
	messages, err := client.StreamChat(ctx, id, text, t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	finished := false
	for {
		select {
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		case msg, ok := <-messages:
			if !ok {
				if !finished {
					t.Fatal("chat closed without a final response")
				}
				return
			}
			if msg.Err != nil {
				t.Fatal(msg.Err)
			}
			finished = finished || msg.Type == agentclient.TypeDone
		}
	}
}

// This is a transport contract test, not an ask_user tool test: the producer
// and resolution are injected at the registry; chat, task storage and both
// observation connections are real. The UI separately tests notice and pulse.
func TestInputRequestAcceptanceAcrossAttachments(t *testing.T) {
	s, store := newServerWithStore(t)
	seedObservedTask(t, s, "main", "release-tests", "child")
	s.SetCloudLLMProvider(&scriptedProvider{caps: inferenceCapabilities(), scripts: [][]llm.Block{
		{{Type: llm.BlockText, Text: "Acknowledged the unrelated update."}},
		{{Type: llm.BlockText, Text: "The child task completed."}},
	}})
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	a, b := taskObserverClient(t, s), taskObserverClient(t, s)
	firstCtx, disconnect := context.WithCancel(ctx)
	defer disconnect()
	first := attachForInputAcceptance(t, firstCtx, a, "main")
	second := attachForInputAcceptance(t, ctx, b, "main")
	state := func(snapshot bool, closed string, opened ...*proto.InputRequest) *proto.InputRequestState {
		return &proto.InputRequestState{ConversationId: "main", Snapshot: snapshot, ClosedId: closed, Opened: opened}
	}
	both := func(want *proto.InputRequestState) {
		t.Helper()
		expectInputAcceptanceState(t, ctx, first, want)
		expectInputAcceptanceState(t, ctx, second, want)
	}
	both(state(true, ""))
	one := &proto.InputRequest{Id: "release", Source: "release-tests", Question: "Which release?", Kind: "prose"}
	two := &proto.InputRequest{Id: "window", Source: "main", Question: "Which window?", Kind: "prose"}
	for _, req := range []*proto.InputRequest{one, two} {
		if !s.inputRequests.open("main", req.Id, req.Source, req.Question, req.Kind) {
			t.Fatalf("could not open fixture %s", req.Id)
		}
		both(state(false, "", req))
	}
	if s.inputRequests.open("main", one.Id, one.Source, one.Question, one.Kind) {
		t.Fatal("producer retry accepted")
	}
	child := attachForInputAcceptance(t, ctx, b, "child")
	expectInputAcceptanceState(t, ctx, child, &proto.InputRequestState{ConversationId: "child", Snapshot: true})
	if ok, err := store.(conversation.TaskStore).FinishTask(ctx, conversation.TaskRecord{ID: "release-tests", ParentID: "main", ChildID: "child", Status: "completed"}); err != nil || !ok {
		t.Fatalf("child completion: applied=%v err=%v", ok, err)
	}
	completeInputAcceptanceTurn(t, ctx, a, "main", "Unrelated status update")
	// Catch a premature close caused by finishing the task or sending chat.
	expectInputAcceptanceState(t, ctx, attachForInputAcceptance(t, ctx, a, "main"), state(true, "", one, two))
	if !s.inputRequests.close("main", one.Id, one.Kind) {
		t.Fatal("first fixture no longer open")
	}
	both(state(false, one.Id))
	disconnect()
	first = attachForInputAcceptance(t, ctx, a, "main")
	expectInputAcceptanceState(t, ctx, first, state(true, "", two))
	if !s.inputRequests.close("main", two.Id, two.Kind) {
		t.Fatal("second fixture no longer open")
	}
	both(state(false, two.Id))
}

// Use fresh gRPC endpoints, server instances, stores and permission brokers.
// A prose fixture stays open until teardown; the approval is a real waiter
// invalidated by cancellation, not an approval-shaped registry entry.
func TestInputRequestAcceptanceColdRestart(t *testing.T) {
	path := filepath.Join(t.TempDir(), "conversations.db")
	const owner, approval = "restart", "stale-approval"
	gated := &gatedExecTool{}
	configure := func(s *Server, script ...[]llm.Block) {
		registry := agenttools.NewRegistry()
		registry.MustRegister(gated)
		s.SetToolRegistry(registry)
		s.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
		s.SetCloudLLMProvider(&scriptedProvider{caps: inferenceCapabilities(), scripts: script})
	}
	t.Run("before restart", func(t *testing.T) {
		s, store := newServerWithStore(t, path)
		if err := store.(conversation.TaskStore).InitTasks(t.Context()); err != nil {
			t.Fatal(err)
		}
		configure(s, []llm.Block{{Type: llm.BlockToolUse, ToolUseID: approval, ToolName: gated.Name(), ToolInput: json.RawMessage(`{}`)}})
		ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
		defer cancel()
		client := taskObserverClient(t, s)
		question := &proto.InputRequest{Id: "unsaved", Question: "Which target?", Source: "main", Kind: "prose"}
		if !s.inputRequests.open(owner, question.Id, question.Source, question.Question, question.Kind) {
			t.Fatal("could not open prose fixture")
		}
		updates := attachForInputAcceptance(t, ctx, client, owner)
		expectInputAcceptanceState(t, ctx, updates, &proto.InputRequestState{ConversationId: owner, Snapshot: true, Opened: []*proto.InputRequest{question}})
		published := make(chan string, 1)
		done := make(chan struct{})
		stream := &immediatePermissionStream{ctx: ctx, reply: func(p *proto.PermissionRequired) { published <- p.ToolUseId }}
		go func() {
			defer close(done)
			_ = s.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{ConversationId: owner, Input: "work before restart"}, stream)
		}()
		defer func() {
			cancel()
			<-done
		}()
		select {
		case id := <-published:
			if id != approval {
				t.Fatalf("unexpected approval ID %q", id)
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
		for {
			u := nextInputAcceptanceUpdate(t, ctx, updates)
			if u.Response.GetPermissionRequired().GetToolUseId() == approval {
				break
			}
		}
		s.turnBroker.CancelTurn(owner)
	})
	if t.Failed() {
		return
	}
	t.Run("after restart", func(t *testing.T) {
		s, store := newServerWithStore(t, path)
		if err := store.(conversation.TaskStore).InitTasks(t.Context()); err != nil {
			t.Fatal(err)
		}
		configure(s, []llm.Block{{Type: llm.BlockText, Text: "Fresh turn."}})
		ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
		defer cancel()
		client := taskObserverClient(t, s)
		// Require a server rejection, not just a transport error or timeout.
		const rejected = "permission decision was not accepted"
		if err := client.AllowToolCall(ctx, owner, approval); err == nil || err.Error() != rejected {
			t.Fatalf("allow for old waiter: got %v, want %q", err, rejected)
		}
		if err := client.DenyToolCall(ctx, owner, approval); err == nil || err.Error() != rejected {
			t.Fatalf("deny for old waiter: got %v, want %q", err, rejected)
		}
		turns, err := client.ResumeConversation(ctx, owner)
		if err != nil || len(turns) == 0 {
			t.Fatalf("expected durable conversation after restart: %d turns, err=%v", len(turns), err)
		}
		updates := attachForInputAcceptance(t, ctx, client, owner)
		u := nextInputAcceptanceUpdate(t, ctx, updates)
		if want := (&proto.InputRequestState{ConversationId: owner, Snapshot: true}); !gproto.Equal(u.InputRequests, want) {
			t.Fatalf("first attachment update=%+v; want empty snapshot", u)
		}
		completeInputAcceptanceTurn(t, ctx, client, owner, "work after restart")
		for {
			u := nextInputAcceptanceUpdate(t, ctx, updates)
			if u.Response.GetPermissionRequired() != nil || u.InputRequests != nil {
				t.Fatalf("reanimated old input during replay: %+v", u)
			}
			if u.Response.GetTokenDelta().GetContent() == "Fresh turn." {
				break
			}
		}
		if got := gated.execCount(); got != 0 {
			t.Fatalf("old approval executed gated tool %d times", got)
		}
	})
}

// Attach after registration, without consuming the permission's original turn frame.
func TestPermissionDecisionFromFreshAttachment(t *testing.T) {
	s, _ := newServerWithStore(t)
	const owner = "main"
	gated := &gatedExecTool{}
	registry := agenttools.NewRegistry()
	registry.MustRegister(gated)
	s.SetToolRegistry(registry)
	s.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
	s.SetCloudLLMProvider(&scriptedProvider{caps: inferenceCapabilities(), scripts: [][]llm.Block{{{Type: llm.BlockToolUse, ToolUseID: "use", ToolName: gated.Name(), ToolInput: json.RawMessage(`{}`)}}, {{Type: llm.BlockText, Text: "Done"}}}})
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	client := taskObserverClient(t, s)
	ready := make(chan struct{})
	done := make(chan struct{})
	go func() {
		defer close(done)
		_ = s.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{ConversationId: owner, Input: "work"}, &immediatePermissionStream{ctx: ctx, reply: func(*proto.PermissionRequired) { close(ready) }})
	}()
	defer func() { cancel(); <-done }()
	select {
	case <-ready:
	case <-ctx.Done():
		t.Fatal(ctx.Err())
	}
	updates := attachForInputAcceptance(t, ctx, client, owner)
	state := nextInputAcceptanceUpdate(t, ctx, updates).InputRequests
	if !state.GetSnapshot() || len(state.Opened) != 1 {
		t.Fatalf("snapshot: %v", state)
	}
	r := state.Opened[0]
	if r.GetPermission().GetToolUseId() != "use" || r.Id != r.Permission.InputRequestId || r.DecisionConversationId != owner {
		t.Fatalf("wrong gate: %v", r)
	}
	if err := client.DenyToolCall(ctx, r.DecisionConversationId, r.Permission.ToolUseId); err != nil {
		t.Fatal(err)
	}
	expectInputAcceptanceState(t, ctx, updates, &proto.InputRequestState{ConversationId: owner, ClosedId: r.Id})
	if err := client.AllowToolCall(ctx, owner, "use"); err == nil {
		t.Fatal("decision reused")
	}
}
