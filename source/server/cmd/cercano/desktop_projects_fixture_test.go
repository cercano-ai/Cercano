package main

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// Host for the desktop's ProjectsIntegrationTests, which builds and runs this test
// binary. Real projects_rpc handlers over a temporary SQLite store on loopback;
// synthetic chats only. Mode "older" stands in for an agent built before the
// project RPCs: every project method answers UNIMPLEMENTED, as an unregistered
// gRPC method does.
func TestDesktopProjectsFixture(t *testing.T) {
	mode := os.Getenv("CERCANO_DESKTOP_PROJECTS")
	if mode == "" {
		t.Skip("run by the desktop tests")
	}
	if home := os.Getenv("HOME"); home == "" || !strings.HasPrefix(home, os.TempDir()) && !strings.HasPrefix(home, "/tmp") && !strings.HasPrefix(home, "/private/") {
		t.Fatalf("refusing to run without a temporary HOME: %q", home)
	}
	ctx := context.Background()
	state, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	st, err := conversation.Open(filepath.Join(state, "conversations.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = st.Close() })
	dirs := map[string]string{}
	for _, name := range []string{"alpha", "beta", "fresh"} {
		dirs[name] = filepath.Join(state, "work", name)
		if err := os.MkdirAll(dirs[name], 0o700); err != nil {
			t.Fatal(err)
		}
	}
	chats := map[string]string{"synthetic-a": dirs["alpha"], "synthetic-b": dirs["beta"]}
	for id, dir := range chats {
		if err := st.EnsureConversation(ctx, id, dir, ""); err != nil {
			t.Fatal(err)
		}
		// History lists only chats with a persisted turn.
		if err := st.Append(ctx, conversation.Turn{ID: id + "-turn", ConversationID: id, Role: "user", Content: "synthetic fixture prompt", CreatedAt: time.Now()}); err != nil {
			t.Fatal(err)
		}
	}
	srv := server.NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil, nil, nil, nil,
		filepath.Join(state, "routing"), filepath.Join(state, "failures"))
	var opts []grpc.ServerOption
	if mode == "older" {
		opts = append(opts, grpc.ChainUnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
			switch info.FullMethod {
			case pb.Agent_GetProjectSnapshot_FullMethodName, pb.Agent_MutateProjects_FullMethodName,
				pb.Agent_UndoProjectAction_FullMethodName, pb.Agent_CreateProjectChat_FullMethodName:
				return nil, status.Errorf(codes.Unimplemented, "unknown method %s", info.FullMethod)
			}
			return next(ctx, req)
		}))
	}
	transport := grpc.NewServer(opts...)
	pb.RegisterAgentServer(transport, srv)
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	go transport.Serve(listener)
	t.Cleanup(transport.Stop)
	ready, _ := json.Marshal(map[string]string{"address": listener.Addr().String(), "alpha": dirs["alpha"], "beta": dirs["beta"], "fresh": dirs["fresh"]})
	fmt.Printf("\nREADY %s\n", ready)
	_, _ = io.Copy(io.Discard, os.Stdin) // the desktop closes stdin when it is done

	// Filing is metadata only: existing chats keep their directories.
	for id, dir := range chats {
		info, err := st.Get(ctx, id)
		if err != nil || info.ProjectDir != dir {
			t.Fatalf("chat %s changed: %+v %v", id, info, err)
		}
	}
	ps := st.(conversation.ProjectStore)
	snap, err := ps.ProjectSnapshot(ctx, "cercano-agent")
	if err != nil {
		t.Fatal(err)
	}
	summary, _ := json.Marshal(map[string]any{"revision": snap.Revision, "projects": len(snap.Projects), "memberships": snap.Memberships})
	fmt.Printf("FINAL %s\n", summary)
	if mode == "older" && (snap.Revision != 0 || len(snap.Projects) != 0) {
		t.Fatalf("older agent saved project state: %s", summary)
	}
}
