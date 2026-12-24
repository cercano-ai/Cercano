package server

import (
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"

	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
)

func routingUpdateServer(t *testing.T) *Server {
	t.Helper()
	s, _ := newTestServer()
	path := filepath.Join(t.TempDir(), "config.yaml")
	s.cfgSvc.SetPath(path)
	base, err := config.Load(path)
	if err != nil {
		t.Fatal(err)
	}
	c := s.cfgSvc.Get().WithSnapshot(base.Snapshot())
	c.LocalRedirect = config.DestinationPrimary
	c.SecondaryRedirect = config.DestinationPrimary
	c.ActiveCloudProfile = "messages-one"
	c.ModelProfiles = config.Defaults().ModelProfiles
	if err := s.cfgSvc.Set(c); err != nil {
		t.Fatal(err)
	}
	if err := s.cfgSvc.Secrets().Set("messages-one", "fixture-key"); err != nil {
		t.Fatal(err)
	}
	if err := s.rebuildCloud(); err != nil {
		t.Fatal(err)
	}
	s.SetOpenLLMProvider(&watchdogTaskProvider{})
	return s
}

func TestUpdateConfigPrimaryCloudServesWithoutLocalCalls(t *testing.T) {
	credentialtest.Enable(t)
	s := routingUpdateServer(t)
	reply, err := s.UpdateConfig(t.Context(), &proto.UpdateConfigRequest{})
	if err != nil || !reply.Success {
		t.Fatalf("update: %v %+v", err, reply)
	}
	// Replace transports only, retaining the routing graph captured by UpdateConfig.
	// Neither fixture performs network requests or starts a local runtime.
	cloud, local := &watchdogTaskProvider{}, &watchdogTaskProvider{}
	s.SetCloudLLMProvider(cloud)
	s.SetOpenLLMProvider(local)
	engine := dispatch.NewEngine(s.DispatchCandidates, nil)
	result, err := engine.Dispatch(t.Context(), dispatch.Spec{Mode: dispatch.OneShot, Role: dispatch.RoleCoproc, RoutingTask: config.TaskReconnaissance, Prompt: "fixture"})
	if err != nil {
		t.Fatal(err)
	}
	// The configured provider set's primary chain is cloud; the cloud entry serves
	// and the local runtime is never contacted.
	if !result.IsCloud || len(cloud.calls) != 1 || len(local.calls) != 0 {
		t.Fatalf("primary cloud dispatch: isCloud=%v cloud calls=%d local calls=%d", result.IsCloud, len(cloud.calls), len(local.calls))
	}
}

func TestUpdateConfigUnrelatedSettingKeepsProviderGraph(t *testing.T) {
	credentialtest.Enable(t)
	s := routingUpdateServer(t)
	before := s.CloudLLMProvider()
	reply, err := s.UpdateConfig(t.Context(), &proto.UpdateConfigRequest{WatchdogEnabled: "true"})
	if err != nil || !reply.Success {
		t.Fatalf("update: %v %+v", err, reply)
	}
	if s.CloudLLMProvider() != before {
		t.Fatal("unrelated setting rebuilt cloud providers")
	}
}

func TestUpdateConfigRejectedSaveLeavesLiveState(t *testing.T) {
	credentialtest.Enable(t)
	s := routingUpdateServer(t)
	draft := s.cfgSvc.Get()
	draft.CloudProfiles = []config.CloudProfile{{Name: "messages-one", Flavor: "messages", Provider: "anthropic"}}
	if err := s.cfgSvc.Set(draft); err != nil {
		t.Fatal(err)
	}
	before := s.cfgSvc.Get()
	watchdog := s.watchdog
	graph := s.DispatchCandidates()
	path := s.cfgSvc.Path()
	other, err := config.Load(path)
	if err != nil {
		t.Fatal(err)
	}
	other.Port = "12345"
	if _, err = config.SaveSnapshot(other, path, other.Snapshot()); err != nil {
		t.Fatal(err)
	}
	disk, _ := os.ReadFile(path)
	reply, err := s.UpdateConfig(t.Context(), &proto.UpdateConfigRequest{ CloudApiKey: "rejected-fixture-key",
		CompactionEnabled: "false", ToolElisionOnly: "true", ElideToolResults: "false",
	})
	if err == nil || !strings.Contains(err.Error(), "reload and reconcile") {
		t.Fatalf("expected save conflict, got %v %+v", err, reply)
	}
	if !reflect.DeepEqual(before, s.cfgSvc.Get()) {
		t.Fatal("rejected save changed live config")
	}
	if watchdog != s.watchdog || !sameGraph(graph, s.DispatchCandidates()) {
		t.Fatal("rejected save changed provider/watchdog")
	}
	key, err := s.cfgSvc.Secrets().Get("messages-one")
	if err != nil || key != "fixture-key" {
		t.Fatal("rejected save changed credential")
	}
	after, _ := os.ReadFile(path)
	if string(after) != string(disk) {
		t.Fatal("rejected save changed disk")
	}
	response, err := s.UpdateRoutingAssignments(t.Context(), &proto.UpdateRoutingAssignmentsRequest{Assignments: &proto.RoutingAssignments{}})
	if err != nil || response.Ok {
		t.Fatalf("stale routing: %v %+v", err, response)
	}
	if !reflect.DeepEqual(before, s.cfgSvc.Get()) || !sameGraph(graph, s.DispatchCandidates()) {
		t.Fatal("rejected routing changed live state")
	}
}

func sameGraph(a, b inference.Tiers) bool {
	return a.Cloud == b.Cloud && a.Open == b.Open && reflect.DeepEqual(a.DeveloperConfig, b.DeveloperConfig) && reflect.DeepEqual(a.Destinations, b.Destinations)
}
