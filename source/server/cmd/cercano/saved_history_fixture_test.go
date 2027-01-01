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
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// Host for the desktop's SavedHistoryIntegrationTests and the terminal client's
// TestSavedHistoryJourney, which run this test binary. It owns "mine", which has the
// sub-agent "child"; "other" is a saved chat. All state is in temporary directories.
func TestSavedHistoryFixture(t *testing.T) {
	if os.Getenv("CERCANO_SAVED_HISTORY_FIXTURE") == "" {
		t.Skip("run by the client tests")
	}
	ctx := context.Background()
	o, auth := developmentProductionFixture(t)
	contract := conversation.DevelopmentCoexistenceDeclaration()
	check := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	store, err := conversation.OpenCoexistence(ctx, o.Identity.Store, contract)
	check(err)
	owners := map[string]*conversation.Ownership{}
	for _, id := range []string{"mine", "child", "other"} {
		owners[id], err = conversation.AcquireOwnership(ctx, store, id, "earlier-host")
		check(err)
		owned := conversation.WithOwnership(ctx, owners[id])
		if id == "child" {
			owned = conversation.WithOwnership(ctx, owners[id], owners["mine"])
			check(store.EnsureSubagentConversation(owned, id, "mine", "", "fixture", nil))
		} else {
			check(store.EnsureConversation(owned, id, "", "fixture"))
		}
		for i, turn := range []conversation.Turn{
			{Role: "user", Content: "question in " + id},
			{Role: "assistant", Content: "checking in " + id, BlocksJSON: `[{"type":"text","text":"checking in ` + id + `"},{"type":"tool_use","id":"call-` + id + `","name":"Bash","input":{"cmd":"SECRET"}}]`},
			{Role: "user", BlocksJSON: `[{"type":"tool_result","tool_use_id":"call-` + id + `","content":"SECRET"},{"type":"image","media_type":"image/png","image_data":"U0VDUkVU"}]`},
			{Role: "assistant", Content: "answer in " + id},
		} {
			turn.ID, turn.ConversationID = fmt.Sprintf("%s-%d", id, i), id
			check(store.Append(owned, turn))
		}
		check(store.UpdateRecap(owned, id, "recap SECRET "+id))
	}
	for _, owner := range owners {
		check(owner.Release(ctx))
		owner.Close()
	}
	check(store.Close())

	cfg, err := config.Load(o.ConfigAuthority)
	check(err)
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
	check(err)
	srv.SetToolRegistry(agenttools.NewRegistry())
	transport := grpc.NewServer(append(auth.ServerOptions(), grpc.StatsHandler(srv.TerminalLifetimeStats()))...)
	pb.RegisterAgentServer(transport, srv)
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	check(err)
	go transport.Serve(listener)
	t.Cleanup(transport.Stop)
	owner, err := srv.Retain(ctx, "mine")
	check(err)
	selection := filepath.Join(o.State, "session.json")
	check(launchExclusive(selection, launchSelection{Identity: o.Identity, Endpoint: listener.Addr().String(),
		TokenFile: filepath.Join(filepath.Dir(o.State), "token"), Conversation: owner.Conversation, Epoch: owner.Epoch}))
	ready, _ := json.Marshal(map[string]string{"selection": selection})
	fmt.Printf("\nREADY %s\n", ready)
	_, _ = io.Copy(io.Discard, os.Stdin) // the client closes stdin when it is done
}
