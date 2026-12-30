package main

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// Hosts for the desktop's SettingsPermissionsIntegrationTests, which builds and runs
// this test binary. All state is in temporary directories.
func TestDesktopSettingsFixture(t *testing.T) {
	mode := os.Getenv("CERCANO_DESKTOP_SETTINGS")
	if mode == "" {
		t.Skip("run by the desktop tests")
	}
	o, auth := developmentProductionFixture(t)
	serve := func(srv *server.Server, endpoint string) {
		owner, err := srv.Retain(context.Background(), "chat")
		if err != nil {
			t.Fatal(err)
		}
		selection := filepath.Join(o.State, "session.json")
		record := launchSelection{Identity: o.Identity, Endpoint: endpoint, TokenFile: filepath.Join(filepath.Dir(o.State), "token"),
			Conversation: owner.Conversation, Epoch: owner.Epoch}
		if err := launchExclusive(selection, record); err != nil {
			t.Fatal(err)
		}
		ready, _ := json.Marshal(map[string]string{"selection": selection, "config": o.ConfigAuthority})
		fmt.Printf("\nREADY %s\n", ready)
		_, _ = io.Copy(io.Discard, os.Stdin) // the desktop closes stdin when it is done
	}
	if mode == "ordinary" {
		startOrdinaryGenerationFixtureWithPolicy(t, o, auth, true, nil, func(srv *server.Server, _ developmentHostOptions, endpoint string, _ func()) {
			serve(srv, endpoint)
		})
		return
	}
	cfg, err := config.Load(o.ConfigAuthority)
	if err != nil {
		t.Fatal(err)
	}
	contract := conversation.DevelopmentCoexistenceDeclaration()
	srv, err := server.NewPreparedServer(context.Background(), server.PreparedServerOptions{
		Coexistence: server.CoexistenceOptions{
			StorePath: o.Identity.Store, Host: o.Host, Build: o.Identity.Build, Contract: contract, ControlAuthorize: auth.Authorize,
			Reload:             func(context.Context, conversation.Store, *conversation.Ownership) error { return nil },
			CloseParticipation: func(context.Context) error { return nil },
		},
		Config: cfg, ConfigPath: o.ConfigAuthority, WritableSettings: mode != "frozen",
		RoutingPath: filepath.Join(o.State, "routing"), FailurePath: filepath.Join(o.State, "failures"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		},
	}, nil, nil, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	opts := append(auth.ServerOptions(), grpc.StatsHandler(srv.TerminalLifetimeStats()))
	if mode == "legacy" { // a limited host from before edit_permissions
		opts = append(opts, grpc.ChainUnaryInterceptor(func(ctx context.Context, req any, _ *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
			reply, err := next(ctx, req)
			if config, ok := reply.(*pb.GetConfigResponse); ok && config != nil {
				config.EditPermissions = nil
			}
			return reply, err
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
	serve(srv, listener.Addr().String())
}
