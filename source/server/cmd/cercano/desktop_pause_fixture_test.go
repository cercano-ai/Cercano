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
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// Host for the desktop's PauseRestartIntegrationTests, which builds and runs this
// test binary. The runs are recorded and their store closed before the host
// starts, as after a restart. All state is in temporary directories.
func TestDesktopPauseFixture(t *testing.T) {
	if os.Getenv("CERCANO_DESKTOP_PAUSE") == "" {
		t.Skip("run by the desktop tests")
	}
	ctx := context.Background()
	o, auth := developmentProductionFixture(t)
	contract := conversation.DevelopmentCoexistenceDeclaration()
	seed, err := conversation.OpenCoexistence(ctx, o.Identity.Store, contract)
	if err != nil {
		t.Fatal(err)
	}
	blocker, _ := json.Marshal(conversation.AutonomyBlocker{Reason: "Which region?", RecordedAt: time.Now()})
	for id, run := range map[string]conversation.AutonomyRun{
		"mine":       {State: "running", BlockerJSON: string(blocker)},
		"background": {State: "running", BlockerJSON: string(blocker)},
		"resumed":    {State: "running"},
		"completed":  {State: "completed", BlockerJSON: string(blocker)},
	} {
		owner, err := conversation.AcquireOwnership(ctx, seed, id, "before-restart")
		if err != nil {
			t.Fatal(err)
		}
		owned := conversation.WithOwnership(ctx, owner)
		if err := seed.EnsureConversation(owned, id, "", "fixture"); err != nil {
			t.Fatal(err)
		}
		if err := seed.Append(owned, conversation.Turn{ID: id + "-turn", ConversationID: id, Role: "user", Content: id}); err != nil {
			t.Fatal(err)
		}
		run.ConversationID = id
		if _, err := seed.CreateAutonomyRun(owned, run); err != nil {
			t.Fatal(err)
		}
		if err := owner.Release(ctx); err != nil {
			t.Fatal(err)
		}
		owner.Close()
	}
	if err := seed.Close(); err != nil {
		t.Fatal(err)
	}

	cfg, err := config.Load(o.ConfigAuthority)
	if err != nil {
		t.Fatal(err)
	}
	srv, err := server.NewPreparedServer(ctx, server.PreparedServerOptions{
		Coexistence: server.CoexistenceOptions{
			StorePath: o.Identity.Store, Host: o.Host, Build: o.Identity.Build, Contract: contract, ControlAuthorize: auth.Authorize,
			Reload:             func(context.Context, conversation.Store, *conversation.Ownership) error { return nil },
			CloseParticipation: func(context.Context) error { return nil },
		},
		Config: cfg, ConfigPath: o.ConfigAuthority,
		RoutingPath: filepath.Join(o.State, "routing"), FailurePath: filepath.Join(o.State, "failures"),
		Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		},
	}, nil, nil, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	srv.SetToolRegistry(agenttools.NewRegistry())
	srv.SetCloudLLMProvider(&recapCompletionProvider{name: "fixture", call: func(context.Context, inference.Call) (inference.Result, error) {
		return inference.Result{Blocks: []llm.Block{{Type: llm.BlockText, Text: "West it is."}}}, nil
	}})
	transport := grpc.NewServer(append(auth.ServerOptions(), grpc.StatsHandler(srv.TerminalLifetimeStats()))...)
	pb.RegisterAgentServer(transport, srv)
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	go transport.Serve(listener)
	t.Cleanup(transport.Stop)
	owner, err := srv.Retain(ctx, "mine")
	if err != nil {
		t.Fatal(err)
	}
	selection := filepath.Join(o.State, "session.json")
	if err := launchExclusive(selection, launchSelection{Identity: o.Identity, Endpoint: listener.Addr().String(),
		TokenFile: filepath.Join(filepath.Dir(o.State), "token"), Conversation: owner.Conversation, Epoch: owner.Epoch}); err != nil {
		t.Fatal(err)
	}
	ready, _ := json.Marshal(map[string]string{"selection": selection})
	fmt.Printf("\nREADY %s\n", ready)
	_, _ = io.Copy(io.Discard, os.Stdin) // the desktop closes stdin when it is done
}
