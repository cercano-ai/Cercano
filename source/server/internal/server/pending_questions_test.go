package server

import (
	"context"
	"net"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	pb "google.golang.org/protobuf/proto"
)

func TestGetPendingQuestionsPreparedGRPC(t *testing.T) {
	s, ownerCtx, owner, _ := preparedWakeFixture(t)
	st := s.persistSvc.Store()
	// "saved" belongs to this host but the caller controls only "parent".
	savedOwner, err := s.Retain(t.Context(), "saved")
	if err != nil {
		t.Fatal(err)
	}
	saved := s.coexistence.owners["saved"]
	t.Cleanup(func() { _ = saved.Close() })
	if err := st.EnsureConversation(conversation.WithOwnership(t.Context(), saved), "saved", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	// This host still holds an old copy of a question for a chat now owned elsewhere.
	moved, err := conversation.AcquireOwnership(t.Context(), st, "moved", "other-host")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = moved.Close() })
	if err := st.EnsureConversation(conversation.WithOwnership(t.Context(), moved), "moved", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	subCtx, finishSub, err := s.beginPreparedDispatch(ownerCtx, owner.Conversation, "sub")
	if err != nil {
		t.Fatal(err)
	}
	if err := st.EnsureSubagentConversation(subCtx, "sub", owner.Conversation, "", "fixture", nil); err != nil {
		t.Fatal(err)
	}
	if err := finishSub(nil); err != nil {
		t.Fatal(err)
	}
	for _, id := range []string{"moved", "sub", owner.Conversation} {
		s.inputRequests.open(id, "q-"+id, "", "Question in "+id, proseRequest)
	}
	s.inputRequests.open("saved", "question", "Task one", "Which check?", proseRequest)
	s.inputRequests.open("saved", "closed", "", "Already answered?", proseRequest)
	s.inputRequests.close("saved", "closed", proseRequest)
	s.inputRequests.openRequest("saved", &proto.InputRequest{Id: "permission", Question: "Allow it?", Kind: "permission",
		Permission: &proto.PermissionRequired{ToolName: "private"}})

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
	base, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	binding := metadata.Pairs(agentclient.PinnedHostMetadata, owner.Host, agentclient.PinnedConversationMetadata, owner.Conversation,
		agentclient.PinnedEpochMetadata, owner.Epoch, agentclient.PinnedTerminalMetadata, "pane")
	bound := metadata.NewOutgoingContext(base, binding)
	deny := func(name string, ctx context.Context, id string, want codes.Code) {
		t.Helper()
		got, err := client.GetPendingQuestions(ctx, &proto.GetPendingQuestionsRequest{ConversationId: id})
		if got != nil || status.Code(err) != want {
			t.Fatalf("%s: response=%v err=%v, want %v", name, got, err, want)
		}
	}
	deny("unbound", base, "saved", codes.InvalidArgument)
	deny("unattached", bound, "saved", codes.PermissionDenied)
	if terminals := s.coexistence.admission.ValidateTerminal(owner, "pane"); terminals == nil {
		t.Fatal("denied read enrolled a terminal")
	}
	_, attachment, _, err := s.BeginTerminalStream(metadata.NewIncomingContext(base, binding), owner.Conversation, 0)
	if err != nil {
		t.Fatal(err)
	}
	defer attachment.Detach()
	for key, value := range map[string]string{
		agentclient.PinnedEpochMetadata: "stale-epoch", agentclient.PinnedHostMetadata: "other-host",
		agentclient.PinnedTerminalMetadata: "other-pane", agentclient.PinnedConversationMetadata: "saved",
	} {
		wrong := binding.Copy()
		wrong.Set(key, value)
		deny(key, metadata.NewOutgoingContext(base, wrong), "saved", codes.PermissionDenied)
	}
	deny("no chat", bound, "", codes.InvalidArgument)
	deny("unknown chat", bound, "missing", codes.NotFound)
	deny("sub-agent", bound, "sub", codes.NotFound)
	deny("other host", bound, "moved", codes.FailedPrecondition)

	before, err := conversation.ReadOwnership(t.Context(), st, "saved")
	if err != nil {
		t.Fatal(err)
	}
	want := &proto.InputRequestState{ConversationId: "saved", Snapshot: true, Opened: []*proto.InputRequest{
		{Id: "question", Source: "Task one", Question: "Which check?", Kind: proseRequest}}}
	read := func(want *proto.InputRequestState) {
		t.Helper()
		got, err := client.GetPendingQuestions(bound, &proto.GetPendingQuestionsRequest{ConversationId: "saved"})
		if err != nil || !pb.Equal(got, want) {
			t.Fatalf("saved questions = %v, %v; want %v", got, err, want)
		}
	}
	read(want)
	read(want) // Reading does not consume the question.
	after, err := conversation.ReadOwnership(t.Context(), st, "saved")
	if err != nil || before != after {
		t.Fatalf("read changed ownership: %+v -> %+v, %v", before, after, err)
	}
	if err := s.coexistence.admission.ValidateTerminal(savedOwner, "pane"); err == nil {
		t.Fatal("read attached the caller to the saved chat")
	}
	s.inputRequests.mu.Lock()
	watchers := len(s.inputRequests.rooms["saved"].watchers)
	s.inputRequests.mu.Unlock()
	if watchers != 0 {
		t.Fatalf("read left %d watchers", watchers)
	}
	s.inputRequests.close("saved", "question", proseRequest)
	read(&proto.InputRequestState{ConversationId: "saved", Snapshot: true})
	attachment.Detach()
	deny("detached", bound, "saved", codes.PermissionDenied)
}

func TestGetPendingQuestionsWithoutCoexistence(t *testing.T) {
	s, _ := newServerWithStore(t)
	if err := s.persistSvc.Store().EnsureConversation(t.Context(), "quiet", "", "fixture"); err != nil {
		t.Fatal(err)
	}
	got, err := s.GetPendingQuestions(t.Context(), &proto.GetPendingQuestionsRequest{ConversationId: "quiet"})
	if err != nil || !pb.Equal(got, &proto.InputRequestState{ConversationId: "quiet", Snapshot: true}) {
		t.Fatalf("empty chat: %v %v", got, err)
	}
	if len(s.inputRequests.rooms) != 0 {
		t.Fatal("read created request state")
	}
}
