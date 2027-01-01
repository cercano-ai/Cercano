package server

import (
	"context"
	"encoding/json"
	"net"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

type toolCallAccessFixture struct {
	s       *Server
	owner   broker.Owner
	address string
	client  proto.AgentClient
	ctx     context.Context
}

// "parent" -> "sub" -> "nested" belong to the caller; "saved" -> "foreign" to another
// chat on the same host. Every conversation holds call "u1".
func newToolCallAccessFixture(t *testing.T) *toolCallAccessFixture {
	t.Helper()
	s, ownerCtx, owner, _ := preparedWakeFixture(t)
	st := s.persistSvc.Store()
	seed := func(ctx context.Context, id string) {
		t.Helper()
		use, _ := json.Marshal([]llm.Block{{Type: llm.BlockToolUse, ToolUseID: "u1", ToolName: "Bash", ToolInput: json.RawMessage(`{"cmd":"` + id + `"}`)}})
		result, _ := json.Marshal([]llm.Block{{Type: llm.BlockToolResult, ToolUseRef: "u1", Content: "output of " + id}})
		for _, turn := range []conversation.Turn{
			{ConversationID: id, Role: "assistant", BlocksJSON: string(use)},
			{ConversationID: id, Role: "user", BlocksJSON: string(result)},
		} {
			if err := st.Append(ctx, turn); err != nil {
				t.Fatal(err)
			}
		}
	}
	dispatch := func(ctx context.Context, parent, child string) context.Context {
		t.Helper()
		childCtx, finish, err := s.beginPreparedDispatch(ctx, parent, child)
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { _ = finish(nil) })
		if err := st.EnsureSubagentConversation(childCtx, child, parent, "", "fixture", nil); err != nil {
			t.Fatal(err)
		}
		seed(childCtx, child)
		return childCtx
	}
	seed(ownerCtx, "parent")
	dispatch(dispatch(ownerCtx, "parent", "sub"), "sub", "nested")

	savedOwner, err := s.Retain(t.Context(), "saved")
	if err != nil {
		t.Fatal(err)
	}
	saved := s.coexistence.owners["saved"]
	t.Cleanup(func() { _ = saved.Close() })
	savedCtx := WithPreparedTaskOwnership(conversation.WithOwnership(t.Context(), saved), savedOwner, saved)
	if err := st.EnsureConversation(savedCtx, "saved", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	seed(savedCtx, "saved")
	dispatch(savedCtx, "saved", "foreign")

	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	host := grpc.NewServer()
	proto.RegisterAgentServer(host, s)
	go host.Serve(listener)
	t.Cleanup(host.Stop)
	conn, err := grpc.NewClient(listener.Addr().String(), grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { conn.Close() })
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	t.Cleanup(cancel)
	return &toolCallAccessFixture{s: s, owner: owner, address: listener.Addr().String(), client: proto.NewAgentClient(conn), ctx: ctx}
}

func (f *toolCallAccessFixture) binding(terminal string) metadata.MD {
	return metadata.Pairs(agentclient.PinnedHostMetadata, f.owner.Host, agentclient.PinnedConversationMetadata, f.owner.Conversation,
		agentclient.PinnedEpochMetadata, f.owner.Epoch, agentclient.PinnedTerminalMetadata, terminal)
}

func (f *toolCallAccessFixture) attach(t *testing.T, terminal string, extra ...string) {
	t.Helper()
	md := metadata.Join(f.binding(terminal), metadata.Pairs(extra...))
	stream, err := f.client.AttachConversation(metadata.NewOutgoingContext(f.ctx, md), &proto.AttachConversationRequest{ConversationId: f.owner.Conversation})
	if err != nil {
		t.Fatal(err)
	}
	header, err := stream.Header()
	if err != nil || len(header.Get("cercano-terminal-attached")) != 1 {
		t.Fatalf("attach %s: %v %v", terminal, header, err)
	}
}

func (f *toolCallAccessFixture) deny(t *testing.T, name string, md metadata.MD, id string, want codes.Code) {
	t.Helper()
	got, err := f.client.GetToolCall(metadata.NewOutgoingContext(f.ctx, md), &proto.GetToolCallRequest{ConversationId: id, ToolUseId: "u1"})
	if got != nil || status.Code(err) != want {
		t.Errorf("%s: response=%v err=%v, want %v", name, got, err, want)
	}
}

func (f *toolCallAccessFixture) allow(t *testing.T, terminal, id string) {
	t.Helper()
	got, err := f.client.GetToolCall(metadata.NewOutgoingContext(f.ctx, f.binding(terminal)), &proto.GetToolCallRequest{ConversationId: id, ToolUseId: "u1"})
	if err != nil || !got.GetFound() || got.GetArgsJson() != `{"cmd":"`+id+`"}` || got.GetResult() != "output of "+id {
		t.Errorf("owner read of %s: %v, %v", id, got, err)
	}
}

func TestGetToolCallRequiresTheOwningTerminal(t *testing.T) {
	f := newToolCallAccessFixture(t)
	f.deny(t, "unbound", nil, "sub", codes.InvalidArgument)
	f.deny(t, "unattached", f.binding("pane"), "sub", codes.PermissionDenied)
	if f.s.coexistence.admission.ValidateTerminal(f.owner, "pane") == nil {
		t.Fatal("denied read enrolled a terminal")
	}

	f.attach(t, "pane")
	for _, id := range []string{"parent", "sub", "nested"} {
		f.allow(t, "pane", id)
	}
	miss, err := f.client.GetToolCall(metadata.NewOutgoingContext(f.ctx, f.binding("pane")), &proto.GetToolCallRequest{ConversationId: "sub", ToolUseId: "none"})
	if err != nil || miss.GetFound() {
		t.Errorf("unknown call: %v, %v", miss, err)
	}
	for _, id := range []string{"saved", "foreign", "missing"} {
		f.deny(t, "unrelated "+id, f.binding("pane"), id, codes.PermissionDenied)
	}
	for key, value := range map[string]string{
		agentclient.PinnedEpochMetadata: "stale-epoch", agentclient.PinnedHostMetadata: "other-host",
		agentclient.PinnedTerminalMetadata: "other-pane", agentclient.PinnedConversationMetadata: "saved",
	} {
		wrong := f.binding("pane")
		wrong.Set(key, value)
		f.deny(t, key, wrong, "sub", codes.PermissionDenied)
	}
	duplicate := f.binding("pane")
	duplicate.Append(agentclient.PinnedConversationMetadata, "saved")
	f.deny(t, "duplicate binding", duplicate, "foreign", codes.InvalidArgument)
	takeover := f.binding("other-pane")
	takeover.Set("cercano-takeover-terminal", "pane")
	f.deny(t, "takeover on a read", takeover, "sub", codes.InvalidArgument)

	// An admitted reply viewer still has no detail access.
	watch, err := f.client.ObserveReply(metadata.NewOutgoingContext(f.ctx, f.binding("viewer")), &proto.AttachConversationRequest{ConversationId: "parent"})
	if err != nil {
		t.Fatal(err)
	}
	if header, err := watch.Header(); err != nil || len(header.Get(viewerLifetimeHeader)) != 1 {
		t.Fatalf("viewer was not admitted: %v %v", header, err)
	}
	f.deny(t, "viewer child", f.binding("viewer"), "sub", codes.PermissionDenied)
	f.deny(t, "viewer parent", f.binding("viewer"), "parent", codes.PermissionDenied)

	f.attach(t, "next", "cercano-takeover-terminal", "pane")
	f.deny(t, "replaced terminal", f.binding("pane"), "sub", codes.PermissionDenied)
	f.allow(t, "next", "sub")
}

type toolCallReadHook struct {
	persistsvc.Service
	store conversation.Store
}

func (h toolCallReadHook) Store() conversation.Store { return h.store }

type toolCallHookStore struct {
	conversation.Store
	after func()
}

func (h toolCallHookStore) GetTurns(ctx context.Context, id string) ([]conversation.Turn, error) {
	turns, err := h.Store.GetTurns(ctx, id)
	h.after()
	return turns, err
}

func TestGetToolCallDeniesTakeoverDuringTheRead(t *testing.T) {
	f := newToolCallAccessFixture(t)
	f.attach(t, "pane")
	reads := 0
	f.s.persistSvc = toolCallReadHook{f.s.persistSvc, toolCallHookStore{f.s.persistSvc.Store(), func() {
		reads++
		if _, err := f.s.coexistence.admission.TakeoverTerminal(f.owner, "next", "pane"); err != nil {
			t.Errorf("takeover: %v", err)
		}
	}}}
	f.deny(t, "takeover during read", f.binding("pane"), "sub", codes.PermissionDenied)
	if reads != 1 {
		t.Fatalf("hooked reads = %d", reads)
	}
}

// The terminal client's own path: pinned dial, standing attachment, then detail reads
// for the main chat and its sub-agent tabs (cli/internal/ui/model.go fetchToolCallCmd).
func TestGetToolCallTerminalClientPath(t *testing.T) {
	f := newToolCallAccessFixture(t)
	contract := conversation.CurrentCoexistenceDeclaration()
	client, err := agentclient.DialPinnedSession(f.ctx, agentclient.PinnedSessionIntent{Endpoint: f.address, HostInstance: f.owner.Host, Build: "A",
		Contract: contract.Contract, SchemaVersion: int32(contract.SchemaVersion), ConversationID: f.owner.Conversation, OwnershipEpoch: f.owner.Epoch})
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	if _, err := client.AttachConversation(f.ctx, "parent"); err != nil {
		t.Fatal(err)
	}
	for _, id := range []string{"parent", "sub", "nested"} {
		got, err := client.GetToolCall(f.ctx, id, "u1")
		if err != nil || !got.Found || got.Result != "output of "+id {
			t.Errorf("terminal read of %s: %+v, %v", id, got, err)
		}
	}
	if got, err := client.GetToolCall(f.ctx, "foreign", "u1"); status.Code(err) != codes.PermissionDenied {
		t.Errorf("terminal read of another chat's child: %+v, %v", got, err)
	}
}
