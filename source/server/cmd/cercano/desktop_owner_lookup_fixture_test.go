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
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// Hosts for the desktop's OwnerLookupIntegrationTests, which builds and runs this
// test binary. Real handlers, token authentication, private host records and the
// real containment adapter. That adapter refuses these hosts because they do not
// run a prepared generation, just as it refuses hosts it cannot inspect.
func TestDesktopOwnerLookupFixture(t *testing.T) {
	mode := os.Getenv("CERCANO_DESKTOP_OWNER_LOOKUP")
	if mode == "" {
		t.Skip("run by the desktop tests")
	}
	ctx := context.Background()
	state, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if err := os.Mkdir(filepath.Join(state, "hosts"), 0700); err != nil {
		t.Fatal(err)
	}
	database := filepath.Join(state, "owned.db")
	if err := conversation.PrepareCoexistence(ctx, database); err != nil {
		t.Fatal(err)
	}
	contract := conversation.CurrentCoexistenceDeclaration()
	start := func(host string) (*server.Server, launchSelection) {
		id := &pb.LifecycleIdentity{Host: host, Build: "build-" + host, Store: database, Contract: contract.Contract, Schema: int32(contract.SchemaVersion)}
		base := filepath.Join(state, "hosts", host)
		if err := devhostauth.Create(base + ".token"); err != nil {
			t.Fatal(err)
		}
		auth, err := devhostauth.Load(host, base+".token")
		if err != nil {
			t.Fatal(err)
		}
		dir := t.TempDir()
		srv, err := server.NewPreparedServer(ctx, server.PreparedServerOptions{
			Coexistence: server.CoexistenceOptions{
				StorePath: database, Host: host, Build: id.Build, Contract: contract,
				ControlAuthorize: auth.Authorize, ControlDial: developmentPeerDial(state, id),
				ResolveSource: developmentSourceResolver(state, id), RecoveryResolveSource: developmentSourceResolver(state, id),
				RecoverySelection: developmentRecoverySelection(state, id), RecoveryGuard: developmentRecoveryGuard(state, id),
				RecoverySource:     newDevelopmentContainedSource(state, id),
				Reload:             func(context.Context, conversation.Store, *conversation.Ownership) error { return nil },
				CloseParticipation: func(context.Context) error { return nil },
			},
			Config: config.Config{OpenRuntime: "synthetic"}, ConfigPath: filepath.Join(dir, "config"),
			RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"),
			Agent: func(st conversation.Store) (*agent.Agent, error) {
				return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
			},
		}, nil, nil, nil, nil)
		if err != nil {
			t.Fatal(err)
		}
		opts := append(auth.ServerOptions(), grpc.StatsHandler(srv.TerminalLifetimeStats()))
		if mode == "old-server" {
			opts = append(opts, grpc.ChainUnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
				if info.FullMethod == pb.Agent_LookupConversationOwner_FullMethodName {
					return nil, status.Error(codes.Unimplemented, "unknown method")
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
		record := launchSelection{Identity: id, Endpoint: listener.Addr().String(), TokenFile: base + ".token"}
		if mode == "mismatch" && host == "A" {
			record.Identity = &pb.LifecycleIdentity{Host: host, Build: "replaced", Store: id.Store, Contract: id.Contract, Schema: id.Schema}
		}
		if err := launchExclusive(base+".json", record); err != nil {
			t.Fatal(err)
		}
		record.Identity = id
		return srv, record
	}
	a, recordA := start("A")
	b, recordB := start("B")
	if err := publishCurrentTarget(state, recordB); err != nil {
		t.Fatal(err)
	}
	owner, err := a.Retain(ctx, "chat")
	if err != nil {
		t.Fatal(err)
	}
	work, err := a.AdmitRetainedWork(owner, broker.ForegroundWork)
	if err != nil {
		t.Fatal(err)
	}
	home, client := recordB, b
	if mode == "own-host" {
		home, client = recordA, a
	}
	session, err := client.Retain(ctx, "home")
	if err != nil {
		t.Fatal(err)
	}
	home.Conversation, home.Epoch = session.Conversation, session.Epoch
	selection := filepath.Join(state, "session.json")
	if err := launchExclusive(selection, home); err != nil {
		t.Fatal(err)
	}
	ready, _ := json.Marshal(map[string]string{"selection": selection, "a": recordA.Endpoint, "b": recordB.Endpoint})
	fmt.Printf("\nREADY %s\n", ready)
	_, _ = io.Copy(io.Discard, os.Stdin) // the desktop closes stdin while still attached

	current, err := conversation.ReadOwnership(ctx, a.GenerationStore(), "chat")
	if err != nil || current.State != "owned" || current.Owner != "A" || current.Epoch != owner.Epoch {
		t.Fatalf("live chat moved: %+v %v", current, err)
	}
	if err := work.Complete(); err != nil {
		t.Fatalf("running work interrupted: %v", err)
	}
	if again, err := a.AdmitRetainedWork(owner, broker.ForegroundWork); err != nil {
		t.Fatalf("live owner closed: %v", err)
	} else if err := again.Complete(); err != nil {
		t.Fatal(err)
	}
	fresh, err := conversation.ReadOwnership(ctx, a.GenerationStore(), "fresh")
	if (mode == "unowned") != (err == nil && fresh.Owner == "B" && fresh.State == "owned") {
		t.Fatalf("unowned chat: %+v %v", fresh, err)
	}
}
