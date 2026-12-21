package server

import (
	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/routingwire"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"context"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	pb "google.golang.org/protobuf/proto"
	"testing"
)

func TestRoutingSettingsAtomicPresence(t *testing.T) {
	credentialtest.Enable(t)
	s, _ := newTestServer()
	c := config.Defaults()
	c.CloudProfiles = []config.CloudProfile{{Name: "p", Flavor: "messages"}, {Name: "pb", Flavor: "messages"}, {Name: "s", Flavor: "messages"}, {Name: "sb", Flavor: "messages"}}
	s.cfgSvc.Set(c)
	assignments := &proto.RoutingAssignments{Primary: "p", PrimaryBackup: "pb", Secondary: "s", SecondaryBackup: "sb", Tasks: map[string]*proto.TaskModelAssignment{"dispatch": {Destination: "secondary", Quality: "standard"}}}
	resp, err := s.UpdateRoutingAssignments(context.Background(), &proto.UpdateRoutingAssignmentsRequest{Assignments: assignments})
	if err != nil || !resp.Ok {
		t.Fatalf("save: %v %v", resp, err)
	}
	// Configured credential failures remain in the chain instead of being
	// dropped as absent providers. Saving succeeds; use reports the typed failure.
	if s.providerSvc.Cloud() == nil {
		t.Fatal("configured credential failure disappeared")
	}
	if _, callErr := s.providerSvc.Cloud().Chat(context.Background(), inference.Call{Tier: "most_capable"}); llm.ClassOf(callErr) != llm.ErrAuth {
		t.Fatalf("credential failure was hidden: %v", callErr)
	}
	// Update stale comment: default dispatch changed from Premium to Standard in cc813c80
	view, err := s.GetCloudProviders(context.Background(), &proto.GetCloudProvidersRequest{})
	if err != nil || view.GetAssignments().GetSecondaryBackup() != "sb" {
		t.Fatalf("view: %v %v", view, err)
	}
	s.UpdateRoutingAssignments(context.Background(), &proto.UpdateRoutingAssignmentsRequest{})
	if s.cfgSvc.Get().SecondaryCloudProfile != "s" {
		t.Fatal("omitted assignments changed bindings")
	}
	invalid := &proto.RoutingAssignments{Primary: "p", Secondary: "s", SecondaryBackup: "s"}
	resp, err = s.UpdateRoutingAssignments(context.Background(), &proto.UpdateRoutingAssignmentsRequest{Assignments: invalid})
	if err != nil || resp.Ok || s.cfgSvc.Get().BackupCloudProfile != "pb" {
		t.Fatal("invalid draft partially applied")
	}
	resp, err = s.UpdateRoutingAssignments(context.Background(), &proto.UpdateRoutingAssignmentsRequest{Assignments: &proto.RoutingAssignments{}})
	if err != nil || !resp.Ok {
		t.Fatalf("clear: %v %v", resp, err)
	}
	got := s.cfgSvc.Get()
	if got.ActiveCloudProfile != "" || got.BackupCloudProfile != "" || got.SecondaryCloudProfile != "" || got.SecondaryBackupCloudProfile != "" || len(got.TaskAssignments) != 0 {
		t.Fatal("clear did not reset assignments")
	}
	if got.TaskAssignment(config.TaskDispatch).Quality != config.CostStandard {
		t.Fatal("cleared task did not inherit Standard")
	}
}

func TestProfileSaveReportsAvailabilityAsWarning(t *testing.T) {
	credentialtest.Enable(t)
	s, _ := newTestServer()
	c := config.Defaults()
	c.ActiveCloudProfile = "no-key"
	c.CloudProfiles = []config.CloudProfile{{Name: "no-key", Flavor: "messages"}}
	s.cfgSvc.Set(c)
	response, err := s.UpsertCloudProfile(context.Background(), &proto.UpsertCloudProfileRequest{Name: "no-key", ModelChoices: &proto.ProfileModelChoices{TierOverrides: map[string]string{"premium": "custom"}}})
	saved := s.cfgSvc.Get().CloudProfiles[0].TierOverrides[config.CostPremium]
	if err != nil || !response.Ok || response.Warning == "" || saved != "custom" {
		t.Fatalf("saved choice=%q but response=%+v err=%v", saved, response, err)
	}
}

func TestDestinationRedirectSettingsAtomicity(t *testing.T) {
	s, _ := newTestServer()
	s.cfgSvc.Set(config.Config{})
	save := func(a *proto.RoutingAssignments, wantOK bool) {
		t.Helper()
		resp, err := s.UpdateRoutingAssignments(context.Background(), &proto.UpdateRoutingAssignmentsRequest{Assignments: a})
		if err != nil || resp.GetOk() != wantOK {
			t.Fatalf("response=%v err=%v", resp, err)
		}
	}
	save(&proto.RoutingAssignments{SecondaryRedirect: "local", LocalRedirect: "primary"}, true)
	save(nil, true)
	if c := s.cfgSvc.Get(); c.SecondaryRedirect != config.DestinationLocal || c.LocalRedirect != config.DestinationPrimary {
		t.Fatal("save or absence lost redirects")
	}
	for _, bad := range []*proto.RoutingAssignments{
		{SecondaryRedirect: "local", LocalRedirect: "secondary"},
		{SecondaryRedirect: "secondary"}, {LocalRedirect: "local"}, {LocalRedirect: "bogus"},
	} {
		save(bad, false)
		if c := s.cfgSvc.Get(); c.SecondaryRedirect != config.DestinationLocal || c.LocalRedirect != config.DestinationPrimary {
			t.Fatal("invalid draft partially applied")
		}
	}
	save(&proto.RoutingAssignments{}, true)
	if c := s.cfgSvc.Get(); c.SecondaryRedirect != "" || c.LocalRedirect != "" {
		t.Fatal("explicit clear failed")
	}
}

func TestTaskTaxonomySettingsAtomicityAndReset(t *testing.T) {
	s, _ := newTestServer()
	s.cfgSvc.Set(config.Config{})
	a := &proto.RoutingAssignments{SecondaryRedirect: "local", Tasks: map[string]*proto.TaskModelAssignment{}}
	for _, def := range config.TaskDefinitions() {
		a.Tasks[string(def.Task)] = &proto.TaskModelAssignment{Quality: "standard"}
	}
	save := func(want bool) {
		t.Helper()
		resp, err := s.UpdateRoutingAssignments(context.Background(), &proto.UpdateRoutingAssignmentsRequest{Assignments: a})
		if err != nil || resp.GetOk() != want {
			t.Fatalf("save=%v err=%v", resp, err)
		}
	}
	save(true)
	view, err := s.GetCloudProviders(context.Background(), &proto.GetCloudProvidersRequest{})
	if err != nil || len(view.GetAssignments().GetTasks()) != len(config.TaskDefinitions()) {
		t.Fatalf("view=%v err=%v", view, err)
	}
	for _, def := range config.TaskDefinitions() {
		got := s.cfgSvc.Get().TaskAssignment(def.Task)
		if got.Destination != def.Default.Destination || got.Quality != config.CostStandard {
			t.Fatalf("saved %s=%+v", def.Task, got)
		}
	}
	a.Tasks["unknown_class"] = &proto.TaskModelAssignment{Destination: "primary"}
	a.SecondaryRedirect = "primary"
	save(false)
	if c := s.cfgSvc.Get(); c.SecondaryRedirect != config.DestinationLocal || len(c.TaskAssignments) != len(config.TaskDefinitions()) {
		t.Fatal("invalid class partially mutated config")
	}
	a = &proto.RoutingAssignments{}
	save(true)
	for _, def := range config.TaskDefinitions() {
		if got := s.cfgSvc.Get().TaskAssignment(def.Task); got != def.Default {
			t.Fatalf("reset %s=%+v", def.Task, got)
		}
	}
}

func TestCompareAndUpdateRouting(t *testing.T) {
	credentialtest.Enable(t)
	s := routingUpdateServer(t, "open_only")
	ctx := t.Context()
	view, err := s.GetCloudProviders(ctx, &proto.GetCloudProvidersRequest{})
	if err != nil {
		t.Fatal(err)
	}
	expected := view.GetAssignments()
	empty := &proto.RoutingAssignments{}
	for _, req := range []*proto.CompareAndUpdateRoutingRequest{{Expected: expected}, {Assignments: empty}} {
		if _, err := s.CompareAndUpdateRouting(ctx, req); status.Code(err) != codes.InvalidArgument {
			t.Fatalf("missing draft: %v", err)
		}
	}
	cycle := &proto.RoutingAssignments{SecondaryRedirect: "local", LocalRedirect: "secondary"}
	resp, err := s.CompareAndUpdateRouting(ctx, &proto.CompareAndUpdateRoutingRequest{Expected: expected, Assignments: cycle})
	if err != nil || resp.GetOk() || resp.GetError() == "" {
		t.Fatalf("cycle: %v %v", resp, err)
	}
	draft := &proto.RoutingAssignments{Tasks: map[string]*proto.TaskModelAssignment{"dispatch": {Destination: "secondary", Quality: "standard"}}}
	resp, err = s.CompareAndUpdateRouting(ctx, &proto.CompareAndUpdateRoutingRequest{Expected: expected, Assignments: draft})
	if err != nil || !resp.GetOk() {
		t.Fatalf("save: %v %v", resp, err)
	}
	// Only the task map differs from this stale expectation.
	_, err = s.CompareAndUpdateRouting(ctx, &proto.CompareAndUpdateRoutingRequest{Expected: empty, Assignments: empty})
	if status.Code(err) != codes.Aborted {
		t.Fatalf("stale: %v", err)
	}
	saved, err := config.Load(s.cfgSvc.Path())
	if err != nil {
		t.Fatal(err)
	}
	if !pb.Equal(draft, routingwire.Assignments(saved)) || !pb.Equal(draft, routingwire.Assignments(s.cfgSvc.Get())) {
		t.Fatal("stale request changed saved routing")
	}
}

func TestCompareAndUpdateRoutingConcurrent(t *testing.T) {
	credentialtest.Enable(t)
	s := routingUpdateServer(t, "open_only")
	expected := routingwire.Assignments(s.cfgSvc.Get())
	type result struct {
		draft *proto.RoutingAssignments
		resp  *proto.UpdateRoutingAssignmentsResponse
		err   error
	}
	start := make(chan struct{})
	results := make(chan result, 2)
	for _, draft := range []*proto.RoutingAssignments{{}, {SecondaryRedirect: "local"}} {
		go func() {
			<-start
			resp, err := s.CompareAndUpdateRouting(t.Context(), &proto.CompareAndUpdateRoutingRequest{Expected: expected, Assignments: draft})
			results <- result{draft, resp, err}
		}()
	}
	close(start)
	winner, loser := <-results, <-results
	if winner.err != nil {
		winner, loser = loser, winner
	}
	if winner.err != nil || !winner.resp.GetOk() || status.Code(loser.err) != codes.Aborted {
		t.Fatalf("want one success and one conflict, got %+v and %+v", winner, loser)
	}
	if got := routingwire.Assignments(s.cfgSvc.Get()); !pb.Equal(got, winner.draft) {
		t.Fatalf("saved %v, winner %v", got, winner.draft)
	}
}
