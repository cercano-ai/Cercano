package ui

import (
	"context"
	"net"
	"path/filepath"
	"strings"
	"testing"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

func TestSettingsFollowHostEditPermissions(t *testing.T) {
	limited := map[string]bool{"tool-loop-max-iterations": true, "elide-tool-results": true, "lossy-tool-elision": true}
	for _, restricted := range []bool{false, true} {
		cfg := &agentclient.Config{EditRestricted: restricted, OpenRuntime: "ollama",
			EditableFields: []string{"tool_loop_max_iterations", "elide_tool_results", "lossy_tool_elision"}}
		sp := &settingsPage{cfg: cfg}
		sections := append(buildSettingsSections(cfg, "strict", ""), sp.devToolsSection())
		seen := 0
		for _, section := range sections {
			fields := section.Fields
			for _, group := range section.Groups {
				fields = append(fields, group.Fields...)
			}
			for _, field := range fields {
				seen++
				_, readOnly := field.(*form.ReadOnlyField)
				// The permission mode has its own RPC, which limited hosts accept.
				want := field.Key() == "port" || restricted && !limited[field.Key()] && field.Key() != "permission-mode"
				if readOnly != want {
					t.Errorf("restricted=%v %s: read-only=%v", restricted, field.Key(), readOnly)
				}
			}
		}
		if seen < 20 {
			t.Fatalf("only %d fields checked", seen)
		}
		for _, row := range append(runtimeConfigRows(cfg), tierRows(cfg)...) {
			if (row.Action.Kind == "") != restricted {
				t.Errorf("restricted=%v %s: action=%q", restricted, row.Label, row.Action.Kind)
			}
		}
	}
}

type savedShutdownServer struct {
	proto.UnimplementedAgentServer
	saved chan string
	stops chan struct{}
}

func (s *savedShutdownServer) UpdateConfig(_ context.Context, r *proto.UpdateConfigRequest) (*proto.UpdateConfigResponse, error) {
	s.saved <- r.GetAgentShutdownOnLastClient()
	return &proto.UpdateConfigResponse{Success: true, Message: "updated"}, nil
}

func (s *savedShutdownServer) ShutdownAgent(context.Context, *proto.ShutdownAgentRequest) (*proto.ShutdownAgentResponse, error) {
	s.stops <- struct{}{}
	return &proto.ShutdownAgentResponse{}, nil
}

// Saving the shutdown preference does not restart the agent, so a pinned terminal
// may save it even though it must refuse restarts.
func TestShutdownPreferenceSavesWhileRestartStaysRefused(t *testing.T) {
	isolateOrdinaryUI(t)
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	fake := &savedShutdownServer{saved: make(chan string, 1), stops: make(chan struct{}, 1)}
	server := grpc.NewServer()
	proto.RegisterAgentServer(server, fake)
	go server.Serve(listener)
	defer server.Stop()
	client, err := agentclient.DialExisting(context.Background(), listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	sp := &settingsPage{agent: client, cfg: &agentclient.Config{}}
	_, cmd, err := sp.onCommit("agent-shutdown-on-last-client", "false")
	if err != nil {
		t.Fatal(err)
	}
	var done settingsCommitDoneMsg
	for _, next := range cmd().(tea.BatchMsg) {
		if msg, ok := next().(settingsCommitDoneMsg); ok {
			done = msg
		}
	}
	if done.err != nil || !strings.Contains(done.status, "after an agent restart") {
		t.Fatalf("save: %q %v", done.status, done.err)
	}
	if got := <-fake.saved; got != "false" {
		t.Fatalf("saved %q", got)
	}
	m := New(devResumeClient(t, filepath.Join(t.TempDir(), "metadata.json")), false).WithDevHost(DevHostSelection{Conversation: "old"}, "test")
	origin := m.shutdownOrigin()
	origin.client = client
	result := dispatchShutdown(origin, "test", &agentclient.ConfigUpdate{OpenRuntime: "ollama"})().(shutdownDecisionMsg)
	if !strings.Contains(result.text, "Restart unavailable") || len(fake.saved) != 0 || len(fake.stops) != 0 {
		t.Fatalf("pinned restart: %q", result.text)
	}
}
