package server

import (
	"context"
	"net"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/grpc/test/bufconn"
	"google.golang.org/protobuf/proto"
)

func TestObserveReplyDispatch(t *testing.T) {
	s, o := preparedTerminalOwner(t)
	path := filepath.Join(t.TempDir(), "token")
	if err := devhostauth.Create(path); err != nil {
		t.Fatal(err)
	}
	auth, err := devhostauth.Load(o.Host, path)
	if err != nil {
		t.Fatal(err)
	}
	lis := bufconn.Listen(1 << 20)
	gs := grpc.NewServer(append(auth.ServerOptions(), grpc.StatsHandler(s.TerminalLifetimeStats()))...)
	pb.RegisterAgentServer(gs, s)
	go gs.Serve(lis)
	defer gs.Stop()
	dial := func(opts ...grpc.DialOption) pb.AgentClient {
		cc, err := grpc.NewClient("passthrough:///viewer", append(opts, grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return lis.DialContext(ctx) }))...)
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { cc.Close() })
		return pb.NewAgentClient(cc)
	}
	client := dial(auth.DialOptions()...)
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	binding := func(terminal, epoch string) context.Context {
		return metadata.AppendToOutgoingContext(ctx, "cercano-host-instance", o.Host, "cercano-conversation-id", o.Conversation, "cercano-ownership-epoch", epoch, "cercano-terminal-attachment", terminal)
	}
	viewer := binding("viewer", o.Epoch)
	req := &pb.AttachConversationRequest{ConversationId: o.Conversation, ObserveInputRequests: true}
	open := func(c pb.AgentClient, ctx context.Context) pb.Agent_ObserveReplyClient {
		t.Helper()
		stream, err := c.ObserveReply(ctx, req)
		if err != nil {
			t.Fatal(err)
		}
		return stream
	}
	reject := func(stream pb.Agent_ObserveReplyClient, want codes.Code) {
		t.Helper()
		if m, err := stream.Recv(); status.Code(err) != want {
			t.Fatalf("want %v, got %v %v", want, m, err)
		}
	}
	reject(open(dial(), viewer), codes.Unauthenticated)
	reject(open(client, viewer), codes.PermissionDenied)
	admission := s.coexistence.admission
	a, err := admission.AttachTerminal(o, "primary")
	if err != nil {
		t.Fatal(err)
	}
	defer a.Detach()
	reject(open(client, ctx), codes.InvalidArgument)
	reject(open(client, binding("primary", o.Epoch)), codes.PermissionDenied)
	reject(open(client, binding("viewer", "stale")), codes.PermissionDenied)
	reject(open(client, metadata.AppendToOutgoingContext(viewer, "cercano-takeover-terminal", "primary")), codes.InvalidArgument)
	_, gen, release := s.turnBroker.BeginTurn(ctx, o.Conversation)
	defer release()
	publish := func(e runner.Event) { s.turnBroker.Publish(o.Conversation, gen, e) }
	publish(runner.Event{Kind: runner.EventProgress, Text: "secret"})
	publish(runner.Event{Kind: runner.EventToken, Text: "reply", PersistedTurnID: "private"})
	stream := open(client, viewer)
	token, err := stream.Recv()
	if err != nil {
		t.Fatal(err)
	}
	epoch := token.TurnEpoch
	if epoch == "" || !proto.Equal(token, &pb.StreamProcessResponse{TurnEpoch: epoch, TurnGeneration: gen, EventSequence: 2, Payload: &pb.StreamProcessResponse_TokenDelta{TokenDelta: &pb.TokenDelta{Content: "reply"}}}) {
		t.Fatal(token)
	}
	publish(runner.Event{Kind: runner.EventToolUseStart, ToolName: "private"})
	publish(runner.Event{Kind: runner.EventAuthentication})
	publish(runner.Event{Kind: runner.EventDone, PersistedTurnID: "private", Result: runner.Result{FinalText: "private", InputTokens: 99}})
	final, err := stream.Recv()
	if err != nil || !proto.Equal(final, &pb.StreamProcessResponse{TurnEpoch: epoch, TurnGeneration: gen, EventSequence: 5, Payload: &pb.StreamProcessResponse_FinalResponse{FinalResponse: &pb.ProcessRequestResponse{}}}) {
		t.Fatal(final, err)
	}
	req.AfterTurnEpoch, req.AfterTurnGeneration, req.AfterEventSequence = epoch, gen, 2
	resumed := open(client, viewer)
	if m, err := resumed.Recv(); err != nil || !proto.Equal(m, final) {
		t.Fatal(m, err)
	}
	if admission.ValidateTerminal(o, "viewer") == nil {
		t.Fatal("viewer enrolled")
	}
	a.Detach()
	reject(stream, codes.PermissionDenied)
	reject(resumed, codes.PermissionDenied)
	a, err = admission.AttachTerminal(o, "primary")
	if err != nil {
		t.Fatal(err)
	}
	defer a.Detach()
	stream = open(client, viewer)
	if _, err := stream.Recv(); err != nil {
		t.Fatal(err)
	}
	closure, err := admission.CloseTerminal(o, "primary")
	if err != nil {
		t.Fatal(err)
	}
	reject(stream, codes.PermissionDenied)
	reject(open(client, viewer), codes.PermissionDenied)
	if err := closure.Reopen(); err != nil {
		t.Fatal(err)
	}
	stream = open(client, viewer)
	if _, err := stream.Recv(); err != nil {
		t.Fatal(err)
	}
	replacement, err := admission.TakeoverTerminal(o, "replacement", "primary")
	if err != nil {
		t.Fatal(err)
	}
	defer replacement.Detach()
	reject(stream, codes.PermissionDenied)
	reject(open(client, binding("primary", o.Epoch)), codes.PermissionDenied)
}
