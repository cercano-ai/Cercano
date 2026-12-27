package server

import (
	"context"
	"net"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
	"google.golang.org/grpc/test/bufconn"
)

// renameRPCClient serves s over an in-memory gRPC transport and returns a client.
func renameRPCClient(t *testing.T, s *Server) pb.AgentClient {
	t.Helper()
	lis := bufconn.Listen(1 << 20)
	g := grpc.NewServer()
	pb.RegisterAgentServer(g, s)
	go func() { _ = g.Serve(lis) }()
	t.Cleanup(g.Stop)
	conn, err := grpc.NewClient("passthrough:///rename-rpc",
		grpc.WithTransportCredentials(insecure.NewCredentials()),
		grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return lis.DialContext(ctx) }))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = conn.Close() })
	return pb.NewAgentClient(conn)
}

func renameRPCServer(t *testing.T, a *agent.Agent) *Server {
	t.Helper()
	dir := t.TempDir()
	s := NewServerWithLogs(a, &fakeRouter{}, nil, nil, nil, filepath.Join(dir, "routing.log"), filepath.Join(dir, "failure.log"))
	t.Cleanup(func() { _ = s.Shutdown() })
	return s
}

func TestRenameConversationRPCNoStoreFails(t *testing.T) {
	for name, a := range map[string]*agent.Agent{
		"nil agent":           nil,
		"agent without store": agent.NewAgent(nil, nil),
	} {
		t.Run(name, func(t *testing.T) {
			c := renameRPCClient(t, renameRPCServer(t, a))
			resp, err := c.RenameConversation(t.Context(), &pb.RenameConversationRequest{ConversationId: "conv-x", Title: "manual"})
			if err == nil {
				t.Fatalf("rename RPC succeeded without a store: %v", resp)
			}
			if got := status.Code(err); got != codes.FailedPrecondition {
				t.Fatalf("code = %v (%v), want FailedPrecondition", got, err)
			}
		})
	}
}

func TestRenameConversationRPCPersistsThroughAutoNamingAndReopen(t *testing.T) {
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "conversations.db")

	store, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	c := renameRPCClient(t, renameRPCServer(t, agent.NewAgent(nil, nil, agent.WithPersistentStore(store))))

	// Manual rename of an existing conversation.
	if err := store.EnsureConversation(ctx, "manual", "/synthetic/proj", "m"); err != nil {
		t.Fatal(err)
	}
	resp, err := c.RenameConversation(ctx, &pb.RenameConversationRequest{ConversationId: "manual", Title: "My Manual Title"})
	if err != nil || !resp.GetOk() {
		t.Fatalf("rename: resp=%v err=%v", resp, err)
	}
	// Manual rename before the first turn (row created by the rename upsert).
	if resp, err := c.RenameConversation(ctx, &pb.RenameConversationRequest{ConversationId: "early", Title: "Early Title"}); err != nil || !resp.GetOk() {
		t.Fatalf("early rename: resp=%v err=%v", resp, err)
	}

	// Automatic naming attempts: first-user-turn derivation and generated title.
	for _, id := range []string{"manual", "early"} {
		if err := store.EnsureConversation(ctx, id, "/synthetic/proj", "m"); err != nil {
			t.Fatal(err)
		}
		if err := store.Append(ctx, conversation.Turn{ConversationID: id, Role: "user", Content: "synthetic first question about widgets"}); err != nil {
			t.Fatal(err)
		}
		if err := store.SetGeneratedTitle(ctx, id, "Generated Widget Title"); err != nil {
			t.Fatal(err)
		}
	}

	// Valid first naming for an un-renamed conversation stays automatic.
	if err := store.EnsureConversation(ctx, "auto", "/synthetic/proj", "m"); err != nil {
		t.Fatal(err)
	}
	if err := store.Append(ctx, conversation.Turn{ConversationID: "auto", Role: "user", Content: "synthetic auto named question"}); err != nil {
		t.Fatal(err)
	}
	derived := conversation.DeriveTitle("synthetic auto named question")
	if got, err := c.GetConversation(ctx, &pb.GetConversationRequest{ConversationId: "auto"}); err != nil || got.GetTitle() != derived {
		t.Fatalf("auto first naming: got %q err=%v, want %q", got.GetTitle(), err, derived)
	}
	if err := store.SetGeneratedTitle(ctx, "auto", "Generated Auto Title"); err != nil {
		t.Fatal(err)
	}

	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	// Reopen the same file behind a fresh agent/server and read over RPC.
	reopened, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = reopened.Close() })
	c2 := renameRPCClient(t, renameRPCServer(t, agent.NewAgent(nil, nil, agent.WithPersistentStore(reopened))))
	want := map[string]string{"manual": "My Manual Title", "early": "Early Title", "auto": "Generated Auto Title"}
	for id, title := range want {
		got, err := c2.GetConversation(ctx, &pb.GetConversationRequest{ConversationId: id})
		if err != nil {
			t.Fatalf("get %s: %v", id, err)
		}
		if got.GetTitle() != title {
			t.Errorf("%s title after reopen = %q, want %q", id, got.GetTitle(), title)
		}
	}
	for id, src := range map[string]string{"manual": "user", "early": "user", "auto": "auto"} {
		info, err := reopened.Get(ctx, id)
		if err != nil || info.TitleSource != src {
			t.Errorf("%s title_source = %q err=%v, want %q", id, info.TitleSource, err, src)
		}
	}
}
