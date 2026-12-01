package server

import (
	"context"
	"encoding/json"
	"net"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/chatroute"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/devhostauth"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/grpc/test/bufconn"
)

func TestPhase4DirectSessionModelCompatibility(t *testing.T) {
	const id = "direct-model"
	want := chatroute.Route{Profile: "saved", Model: "exact-model"}
	set := &proto.SessionModelRequest{ConversationId: id, Action: "set", Profile: want.Profile, Model: want.Model}
	clear := &proto.SessionModelRequest{ConversationId: id, Action: "clear"}
	read := &proto.SessionModelRequest{ConversationId: id}

	t.Run("authenticated attached terminal does not lend write authority", func(t *testing.T) {
		ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
		defer cancel()
		dir := t.TempDir()
		path := filepath.Join(dir, "owned.db")
		contract := conversation.CurrentCoexistenceDeclaration()
		if err := conversation.PrepareCoexistence(ctx, path); err != nil {
			t.Fatal(err)
		}
		s, err := NewPreparedServer(ctx, PreparedServerOptions{
			Coexistence: CoexistenceOptions{StorePath: path, Host: "direct-host", Build: "fixture", Contract: contract, Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }},
			Config:      config.Config{OpenRuntime: "synthetic"}, ConfigPath: filepath.Join(dir, "config"), RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"),
			Agent: func(st conversation.Store) (*agent.Agent, error) {
				return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
			},
		}, nil, nil, nil, nil)
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() {
			s.closeTaskManager()
			for _, o := range s.coexistence.owners {
				_ = o.Close()
			}
			_ = s.coexistence.store.Close()
			if s.visionStore != nil {
				_ = s.visionStore.Close()
			}
		})
		owner, err := s.Retain(ctx, id)
		if err != nil {
			t.Fatal(err)
		}
		pinned := foregroundBinding(ctx, owner)
		_, attachment, _, err := s.BeginTerminalStream(pinned, id, 0)
		if err != nil {
			t.Fatal(err)
		}
		defer attachment.Detach()
		if err := s.ValidateTerminalPane(pinned, id); err != nil {
			t.Fatal(err)
		}
		store := s.coexistence.store
		owned := conversation.WithOwnership(ctx, s.coexistence.owners[id])
		if err := store.EnsureConversation(owned, id, "", ""); err != nil {
			t.Fatal(err)
		}
		if err := store.(chatroute.Store).SetChatRoute(owned, id, &want); err != nil {
			t.Fatal(err)
		}
		observer, err := conversation.OpenCoexistence(ctx, path, contract)
		if err != nil {
			t.Fatal(err)
		}
		defer observer.Close()
		before, err := conversation.ReadOwnership(ctx, observer, id)
		if err != nil {
			t.Fatal(err)
		}
		beforeInfo, err := observer.Get(ctx, id)
		if err != nil {
			t.Fatal(err)
		}

		token := filepath.Join(dir, "token")
		if err := devhostauth.Create(token); err != nil {
			t.Fatal(err)
		}
		auth, err := devhostauth.Load(owner.Host, token)
		if err != nil {
			t.Fatal(err)
		}
		client := directModelClient(t, s, auth)
		md, _ := metadata.FromIncomingContext(pinned)
		rpcCtx := metadata.NewOutgoingContext(ctx, md)
		if _, err := directModelClient(t, s, auth, false).SessionModel(rpcCtx, read); status.Code(err) != codes.Unauthenticated {
			t.Fatalf("pins without authentication: %v", err)
		}
		assertDirectModelStatus(t, rpcCtx, client, read, &want)
		for _, req := range []*proto.SessionModelRequest{clear, set, {ConversationId: id, Action: "tier", Model: "standard"}} {
			if _, err := client.SessionModel(rpcCtx, req); status.Code(err) != codes.Unknown || !strings.Contains(err.Error(), "explicit ownership capability") {
				t.Fatalf("direct %s did not reach the existing ownership refusal: %v", req.Action, err)
			}
			route, err := observer.(chatroute.Store).ChatRoute(ctx, id)
			if err != nil || route == nil || *route != want {
				t.Fatalf("direct %s changed durable route: %v %v", req.Action, route, err)
			}
			after, err := conversation.ReadOwnership(ctx, observer, id)
			if err != nil || after != before {
				t.Fatalf("direct %s changed durable ownership: before=%+v after=%+v err=%v", req.Action, before, after, err)
			}
			afterInfo, err := observer.Get(ctx, id)
			if err != nil || !reflect.DeepEqual(afterInfo, beforeInfo) {
				t.Fatalf("direct %s changed durable conversation: before=%+v after=%+v err=%v", req.Action, beforeInfo, afterInfo, err)
			}
		}
	})

	t.Run("legacy direct set read and clear", func(t *testing.T) {
		credentialtest.Enable(t)
		ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
		defer cancel()
		s, store := newServerWithStore(t, filepath.Join(t.TempDir(), "legacy.db"))
		cfg := config.Defaults()
		cfg.CloudProfiles = []config.CloudProfile{{Name: want.Profile, Provider: "deepinfra", Flavor: "chat_completions", Model: "default-model", BaseURL: "https://example.invalid/v1"}}
		s.SetConfigPersistence("", cfg)
		keys := secrets.NewMemory()
		if err := keys.Set(want.Profile, "fixture-key"); err != nil {
			t.Fatal(err)
		}
		s.SetSecrets(keys)
		client := directModelClient(t, s, nil)
		assertDirectModelStatus(t, ctx, client, read, nil)
		assertDirectModelStatus(t, ctx, client, set, &want)
		assertDirectModelStatus(t, ctx, client, read, &want)
		assertDirectModelStatus(t, ctx, client, clear, nil)
		assertDirectModelStatus(t, ctx, client, clear, nil)
		if route, err := store.(chatroute.Store).ChatRoute(ctx, id); err != nil || route != nil {
			t.Fatalf("legacy clear did not remove durable override: %v %v", route, err)
		}
	})
}

func directModelClient(t *testing.T, s *Server, auth *devhostauth.Auth, authenticate ...bool) proto.AgentClient {
	t.Helper()
	listener := bufconn.Listen(1 << 20)
	t.Cleanup(func() { _ = listener.Close() })
	var serverOpts []grpc.ServerOption
	dialOpts := []grpc.DialOption{grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return listener.DialContext(ctx) })}
	if auth != nil {
		serverOpts = auth.ServerOptions()
		if len(authenticate) == 0 || authenticate[0] {
			dialOpts = append(dialOpts, auth.DialOptions()...)
		}
	}
	gs := grpc.NewServer(serverOpts...)
	proto.RegisterAgentServer(gs, s)
	go func() { _ = gs.Serve(listener) }()
	t.Cleanup(gs.Stop)
	conn, err := grpc.NewClient("passthrough:///direct-model-fixture", dialOpts...)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = conn.Close() })
	return proto.NewAgentClient(conn)
}

func assertDirectModelStatus(t *testing.T, ctx context.Context, client proto.AgentClient, req *proto.SessionModelRequest, want *chatroute.Route) {
	t.Helper()
	resp, err := client.SessionModel(ctx, req)
	if err != nil {
		t.Fatalf("direct action %q: %v", req.Action, err)
	}
	var state chatroute.Status
	if err := json.Unmarshal(resp.GetResultJson(), &state); err != nil {
		t.Fatal(err)
	}
	if (state.Override == nil) != (want == nil) || (want != nil && *state.Override != *want) {
		t.Fatalf("direct action %q: override=%+v want=%+v", req.Action, state.Override, want)
	}
}
