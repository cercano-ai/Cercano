package server

import (
	"context"
	"net"
	"reflect"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

func TestGetTaskMessagesTaskTreeAuthorization(t *testing.T) {
	s, _ := newServerWithStore(t)
	seedObservedTask(t, s, "owner", "task", "child")
	seedObservedTask(t, s, "child", "nested", "grandchild")
	seedObservedTask(t, s, "foreign", "foreign-task", "foreign-child")
	seedObservedTask(t, s, "owner", "empty-task", "empty-child")
	resp, err := s.GetTaskMessages(t.Context(), &proto.GetTaskMessagesRequest{ParentId: "owner", TaskId: "empty-task", ChildId: "empty-child"})
	if err != nil || resp == nil || len(resp.GetMessages()) != 0 || resp.GetTruncated() {
		t.Fatalf("authorized empty history: response=%v, err=%v", resp, err)
	}
	st := s.persistSvc.Store()
	tasks := st.(conversation.TaskStore)
	if err := tasks.InsertTask(t.Context(), conversation.TaskRecord{ID: "bad-link", ParentID: "owner", ChildID: "foreign-child", Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}); err != nil {
		t.Fatal(err)
	}
	if err := st.MarkSubagentDismissed(t.Context(), "child"); err != nil {
		t.Fatal(err)
	}
	for _, tt := range []struct {
		name, parent, task, child string
		code                      codes.Code
	}{
		{"missing parent", " ", "task", "child", codes.InvalidArgument},
		{"missing task", "owner", "", "child", codes.InvalidArgument},
		{"missing child", "owner", "task", "", codes.InvalidArgument},
		{"unknown task", "owner", "missing", "grandchild", codes.NotFound},
		{"foreign tree", "owner", "foreign-task", "foreign-child", codes.NotFound},
		{"wrong child", "owner", "nested", "foreign-child", codes.NotFound},
		{"wrong stored parent", "owner", "bad-link", "foreign-child", codes.NotFound},
		{"dismissed child", "owner", "task", "child", codes.NotFound},
	} {
		t.Run(tt.name, func(t *testing.T) {
			resp, err := s.GetTaskMessages(t.Context(), &proto.GetTaskMessagesRequest{ParentId: tt.parent, TaskId: tt.task, ChildId: tt.child})
			if resp != nil || status.Code(err) != tt.code {
				t.Fatalf("response=%v, err=%v; want %v", resp, err, tt.code)
			}
		})
	}
}

func TestGetTaskMessagesPreparedGRPC(t *testing.T) {
	s, ownerCtx, owner, _ := preparedWakeFixture(t)
	st := s.persistSvc.Store()
	childCtx, finishChild, err := s.beginPreparedDispatch(ownerCtx, owner.Conversation, "child")
	if err != nil {
		t.Fatal(err)
	}
	if err := st.EnsureSubagentConversation(childCtx, "child", owner.Conversation, "", "fixture", nil); err != nil {
		t.Fatal(err)
	}
	if err := st.(conversation.TaskStore).InsertTask(childCtx, conversation.TaskRecord{ID: "nested", ParentID: "child", ChildID: "grandchild", Status: "accepted", CreatedAt: time.Now(), UpdatedAt: time.Now()}); err != nil {
		t.Fatal(err)
	}
	grandCtx, finishGrand, err := s.beginPreparedDispatch(childCtx, "child", "grandchild")
	if err != nil {
		t.Fatal(err)
	}
	if err := st.EnsureSubagentConversation(grandCtx, "grandchild", "child", "", "fixture", nil); err != nil {
		t.Fatal(err)
	}
	s.persistSvc.PersistTurn(grandCtx, "grandchild", llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{
		{Type: llm.BlockReasoning, ReasoningData: "private reasoning"},
		{Type: llm.BlockText, Text: "saved answer"},
		{Type: llm.BlockToolUse, ToolName: "private tool", ToolInput: []byte(`{"secret":true}`)},
	}})
	s.persistSvc.PersistTurn(grandCtx, "grandchild", llm.Message{Role: llm.RoleUser, Blocks: []llm.Block{
		{Type: llm.BlockToolResult, ToolUseRef: "call", Content: "private result"},
	}})
	if err := finishGrand(nil); err != nil {
		t.Fatal(err)
	}
	if err := finishChild(nil); err != nil {
		t.Fatal(err)
	}
	before, err := st.GetTurns(t.Context(), "grandchild")
	if err != nil || len(before) != 2 {
		t.Fatalf("saved turns: %v %v", before, err)
	}

	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	grpcServer := grpc.NewServer()
	proto.RegisterAgentServer(grpcServer, s)
	go grpcServer.Serve(listener)
	t.Cleanup(grpcServer.Stop)
	conn, err := grpc.NewClient(listener.Addr().String(), grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { conn.Close() })
	client := proto.NewAgentClient(conn)
	base, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	binding := metadata.Pairs(agentclient.PinnedHostMetadata, owner.Host, agentclient.PinnedConversationMetadata, owner.Conversation, agentclient.PinnedEpochMetadata, owner.Epoch, agentclient.PinnedTerminalMetadata, "pane")
	bound := metadata.NewOutgoingContext(base, binding)
	req := &proto.GetTaskMessagesRequest{ParentId: owner.Conversation, TaskId: "nested", ChildId: "grandchild"}
	deny := func(ctx context.Context, req *proto.GetTaskMessagesRequest, want codes.Code) {
		t.Helper()
		if resp, err := client.GetTaskMessages(ctx, req); resp != nil || status.Code(err) != want {
			t.Fatalf("unauthorized response=%v, err=%v; want %v", resp, err, want)
		}
	}
	deny(base, req, codes.InvalidArgument)
	deny(bound, req, codes.Unknown) // A correct binding cannot enroll itself.
	_, attachment, _, err := s.BeginTerminalStream(metadata.NewIncomingContext(base, binding), owner.Conversation, 0)
	if err != nil {
		t.Fatal(err)
	}
	defer attachment.Detach()
	deny(bound, &proto.GetTaskMessagesRequest{ParentId: "child", TaskId: "nested", ChildId: "grandchild"}, codes.InvalidArgument)
	stale := binding.Copy()
	stale.Set(agentclient.PinnedEpochMetadata, "stale-epoch")
	deny(metadata.NewOutgoingContext(base, stale), req, codes.Unknown)
	resp, err := client.GetTaskMessages(bound, req)
	if err != nil || resp.GetTruncated() || len(resp.GetMessages()) != 1 || resp.Messages[0].Role != "assistant" || resp.Messages[0].Text != "saved answer" {
		t.Fatalf("filtered gRPC response: %v %v", resp, err)
	}
	attachment.Detach()
	deny(bound, req, codes.Unknown)
	after, err := st.GetTurns(t.Context(), "grandchild")
	if err != nil || !reflect.DeepEqual(before, after) {
		t.Fatalf("saved history changed: %v %v", after, err)
	}
	state, err := conversation.ReadOwnership(t.Context(), st, "grandchild")
	if err != nil || state.State != "released" {
		t.Fatalf("child ownership changed: %+v %v", state, err)
	}
}
