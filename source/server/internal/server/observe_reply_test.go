package server

import (
	"context"
	"net"
	"path/filepath"
	"regexp"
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

func terminalTestClients(t *testing.T, s *Server, host string) (pb.AgentClient, pb.AgentClient) {
	t.Helper()
	path := filepath.Join(t.TempDir(), "token")
	if err := devhostauth.Create(path); err != nil {
		t.Fatal(err)
	}
	auth, err := devhostauth.Load(host, path)
	if err != nil {
		t.Fatal(err)
	}
	lis := bufconn.Listen(1 << 20)
	gs := grpc.NewServer(append(auth.ServerOptions(), grpc.StatsHandler(s.TerminalLifetimeStats()))...)
	pb.RegisterAgentServer(gs, s)
	go gs.Serve(lis)
	t.Cleanup(gs.Stop)
	dial := func(opts ...grpc.DialOption) pb.AgentClient {
		cc, err := grpc.NewClient("passthrough:///viewer", append(opts, grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return lis.DialContext(ctx) }))...)
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { cc.Close() })
		return pb.NewAgentClient(cc)
	}
	client := dial(auth.DialOptions()...)
	return client, dial()
}

func TestOwnedSessionModelDispatch(t *testing.T) {
	s, o := preparedTerminalOwner(t)
	client, unauthenticated := terminalTestClients(t, s, o.Host)
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	binding := func(terminal, epoch string) context.Context {
		return metadata.AppendToOutgoingContext(ctx, "cercano-host-instance", o.Host, "cercano-conversation-id", o.Conversation, "cercano-ownership-epoch", epoch, "cercano-terminal-attachment", terminal)
	}
	owner := binding("primary", o.Epoch)
	req := &pb.SessionModelRequest{ConversationId: o.Conversation, Action: "clear"}
	if _, err := unauthenticated.ChangeOwnedSessionModel(owner, req); status.Code(err) != codes.Unauthenticated {
		t.Fatal(err)
	}
	a, err := client.AttachConversation(owner, &pb.AttachConversationRequest{ConversationId: o.Conversation})
	if err != nil {
		t.Fatal(err)
	}
	if h, err := a.Header(); err != nil || len(h.Get("cercano-terminal-attached")) != 1 {
		t.Fatal(h, err)
	}
	res, err := client.SessionModel(owner, &pb.SessionModelRequest{ConversationId: o.Conversation, Action: "status"})
	if err != nil || !res.GetSupportsOwnedChange() {
		t.Fatal(res, err)
	}
	if _, err := client.ChangeOwnedSessionModel(owner, req); err != nil {
		t.Fatal(err)
	}
	for _, bad := range []context.Context{binding("viewer", o.Epoch), binding("primary", "stale")} {
		if _, err := client.ChangeOwnedSessionModel(bad, req); status.Code(err) != codes.PermissionDenied {
			t.Fatal(err)
		}
	}
}

func TestObserveReplyDispatch(t *testing.T) {
	s, o := preparedTerminalOwner(t)
	client, unauthenticated := terminalTestClients(t, s, o.Host)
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
	const lifetimeKey = "cercano-viewer-lifetime"
	lifetimePattern := regexp.MustCompile(`^[0-9a-f]{32}$`)
	lifetimeOf := func(stream pb.Agent_ObserveReplyClient) string {
		t.Helper()
		md, err := stream.Header()
		values := md.Get(lifetimeKey)
		if err != nil || len(values) != 1 || !lifetimePattern.MatchString(values[0]) {
			t.Fatalf("want one lowercase 16-byte hex viewer lifetime, got %q (%v)", values, err)
		}
		return values[0]
	}
	withLifetime := func(ctx context.Context, lifetime string) context.Context {
		return metadata.AppendToOutgoingContext(ctx, lifetimeKey, lifetime)
	}
	rejectBeforeHeaders := func(c pb.AgentClient, ctx context.Context, want codes.Code) {
		t.Helper()
		stream := open(c, ctx)
		reject(stream, want)
		if md, _ := stream.Header(); len(md) != 0 {
			t.Fatalf("rejected stream sent initial headers: %v", md)
		}
	}
	reject(open(unauthenticated, viewer), codes.Unauthenticated)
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
	stream := open(client, viewer)
	initialLifetime := lifetimeOf(stream) // Available before the first reply event.
	resume := withLifetime(viewer, initialLifetime)
	rejectBeforeHeaders(unauthenticated, resume, codes.Unauthenticated)
	rejectBeforeHeaders(client, withLifetime(binding("primary", o.Epoch), initialLifetime), codes.PermissionDenied)
	rejectBeforeHeaders(client, withLifetime(viewer, ""), codes.PermissionDenied)
	rejectBeforeHeaders(client, withLifetime(resume, initialLifetime), codes.PermissionDenied)
	publish(runner.Event{Kind: runner.EventProgress, Text: "secret"})
	publish(runner.Event{Kind: runner.EventToken, Text: "reply", PersistedTurnID: "private"})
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
	resumed := open(client, resume)
	if got := lifetimeOf(resumed); got != initialLifetime {
		t.Fatalf("resume changed viewer lifetime: got %q, want %q", got, initialLifetime)
	}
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
	rejectBeforeHeaders(client, resume, codes.PermissionDenied)
	stream = open(client, viewer) // Legacy clients can still observe after detach.
	afterDetach := lifetimeOf(stream)
	if afterDetach == initialLifetime {
		t.Fatal("same-ID detach and reconnect reused viewer lifetime")
	}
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
	rejectBeforeHeaders(client, withLifetime(viewer, afterDetach), codes.PermissionDenied)
	stream = open(client, viewer)
	beforeTakeover := lifetimeOf(stream)
	if _, err := stream.Recv(); err != nil {
		t.Fatal(err)
	}
	replacement, err := admission.TakeoverTerminal(o, "replacement", "primary")
	if err != nil {
		t.Fatal(err)
	}
	defer replacement.Detach()
	reject(stream, codes.PermissionDenied)
	rejectBeforeHeaders(client, withLifetime(viewer, beforeTakeover), codes.PermissionDenied)
	stream = open(client, viewer)
	afterTakeover := lifetimeOf(stream)
	if afterTakeover == beforeTakeover {
		t.Fatal("takeover reused viewer lifetime")
	}
	if m, err := stream.Recv(); err != nil || !proto.Equal(m, final) {
		t.Fatal(m, err)
	}
	rejectBeforeHeaders(client, withLifetime(binding("primary", o.Epoch), afterTakeover), codes.PermissionDenied)
}
