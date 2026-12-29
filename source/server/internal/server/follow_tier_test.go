package server

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"reflect"
	"strings"
	"testing"

	"cercano/source/server/internal/chatroute"
	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
)

func followProfile(name, premium string) config.CloudProfile {
	return config.CloudProfile{Name: name, Provider: "custom", Flavor: "chat_completions", BaseURL: "https://example.invalid/v1",
		TierOverrides: map[config.CostTier]string{config.CostPremium: premium, config.CostStandard: name + "-standard"}}
}

// A followed tier uses the settings at the start of each turn. An exact pin does not.
func TestFollowedTierUsesCurrentSettingsAndExactPinDoesNot(t *testing.T) {
	credentialtest.Enable(t)
	srv, store := newServerWithStore(t)
	cfg := config.Defaults()
	cfg.ActiveCloudProfile, cfg.SecondaryCloudProfile = "work", "home"
	cfg.CloudProfiles = []config.CloudProfile{followProfile("work", "before"), followProfile("home", "home-premium")}
	srv.SetConfigPersistence("", cfg)
	keys := secrets.NewMemory()
	_ = keys.Set("work", "fixture")
	_ = keys.Set("home", "fixture")
	srv.SetSecrets(keys)
	call := func(id, action, profile, model string) chatroute.Status {
		t.Helper()
		r, err := srv.SessionModel(t.Context(), &proto.SessionModelRequest{ConversationId: id, Action: action, Profile: profile, Model: model})
		if err != nil {
			t.Fatal(err)
		}
		var state chatroute.Status
		if err := json.Unmarshal(r.ResultJson, &state); err != nil {
			t.Fatal(err)
		}
		return state
	}
	record := &sessionModelRunner{}
	srv.inProcessRunner = record
	turn := func(id string) (*chatroute.Route, error) {
		t.Helper()
		before := len(record.requests)
		err := srv.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{ConversationId: id, Input: "next"}, &fakeStream{ctx: t.Context()})
		if len(record.requests) == before {
			return nil, err
		}
		return record.requests[before].ChatRoute, err
	}
	expect := func(id string, want *chatroute.Route) {
		t.Helper()
		if got, err := turn(id); err != nil || !reflect.DeepEqual(got, want) {
			t.Fatalf("%s: got %+v %v, want %+v", id, got, err, want)
		}
	}

	// The configured tiers ignore a pin to another account, and omit unset tiers.
	s := call("pin", "set", "home", "exact")
	want := []chatroute.ConfiguredRoute{
		{Tier: "premium", Profile: "work", Provider: "custom", Model: "before"},
		{Tier: "standard", Profile: "work", Provider: "custom", Model: "work-standard"}}
	if !reflect.DeepEqual(s.ConfiguredTiers, want) || s.Default == nil || s.Default.Model != "before" {
		t.Fatalf("configured routes: %+v default %+v", s.ConfiguredTiers, s.Default)
	}
	s = call("follow", "follow", "", "premium")
	if s.Override == nil || *s.Override != (chatroute.Route{Profile: "work", Model: "before", Tier: "premium"}) {
		t.Fatalf("follow status: %+v", s.Override)
	}
	expect("follow", &chatroute.Route{Profile: "work", Model: "before"})

	cfg.CloudProfiles = []config.CloudProfile{followProfile("work", "after"), followProfile("home", "home-premium")}
	srv.SetConfigPersistence("", cfg)
	expect("follow", &chatroute.Route{Profile: "work", Model: "after"})
	expect("pin", &chatroute.Route{Profile: "home", Model: "exact"})
	expect("other", nil)

	// Redirected chat settings are followed too.
	cfg.TaskAssignments = map[config.Task]config.TaskAssignment{config.TaskChat: {Destination: config.DestinationSecondary}}
	srv.SetConfigPersistence("", cfg)
	expect("follow", &chatroute.Route{Profile: "home", Model: "home-premium"})
	cfg.SecondaryRedirect = config.DestinationPrimary
	srv.SetConfigPersistence("", cfg)
	expect("follow", &chatroute.Route{Profile: "work", Model: "after"})

	// A subagent conversation never inherits the choice.
	if err := srv.persistSvc.Store().EnsureSubagentConversation(t.Context(), "child", "follow", "/tmp", "", nil); err != nil {
		t.Fatal(err)
	}
	if route, err := store.(chatroute.Store).ChatRoute(t.Context(), "child"); err != nil || route != nil {
		t.Fatal("subagent inherited the tier", route, err)
	}

	// A tier that disappears fails the turn, stays visible, and can be cleared.
	cfg.CloudProfiles[0] = followProfile("work", "")
	srv.SetConfigPersistence("", cfg)
	if route, err := turn("follow"); err == nil || !strings.Contains(err.Error(), "premium tier") {
		t.Fatalf("missing tier fell back: %+v %v", route, err)
	}
	if s = call("follow", "status", "", ""); s.Override == nil || s.Override.Tier != "premium" || s.Override.Model != "" {
		t.Fatalf("missing tier status: %+v", s.Override)
	}
	for _, bad := range [][2]string{{"", "premium"}, {"", "economy"}, {"", ""}, {"", "ultra"}, {"work", "standard"}} {
		if _, err := srv.SessionModel(t.Context(), &proto.SessionModelRequest{ConversationId: "follow", Action: "follow", Profile: bad[0], Model: bad[1]}); err == nil {
			t.Fatal("invalid follow accepted", bad)
		}
	}
	if call("follow", "clear", "", "").Override != nil {
		t.Fatal("clear failed")
	}
	expect("follow", nil)
}

func TestLocalChatHasDefaultButNoSelectableTiers(t *testing.T) {
	cfg := config.Defaults()
	cfg.ActiveCloudProfile = config.ProfileNameLocal
	route, tiers := configuredChatRoutes(cfg, func(config.Tier) string { return "open-model" })
	if route == nil || route.Provider != "Local" || route.Model != "open-model" || tiers == nil || len(tiers) != 0 {
		t.Fatalf("%+v %+v", route, tiers)
	}
}

func TestOpenAICompatibleAccountsListTheirOwnModels(t *testing.T) {
	credentialtest.Enable(t)
	for _, p := range []config.CloudProfile{
		{Flavor: "chat_completions", Backend: "openai"}, {Flavor: "chat_completions", Backend: "gemini"}, {Flavor: "responses"},
	} {
		api := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.URL.Path != "/v1/models" || r.Header.Get("Authorization") != "Bearer fixture" {
				t.Errorf("request %s auth=%q", r.URL.Path, r.Header.Get("Authorization"))
			}
			_, _ = w.Write([]byte(`{"data":[{"id":"exact-id"}]}`))
		}))
		s, _ := newTestServer()
		if err := s.cfgSvc.Secrets().Set("work", "fixture"); err != nil {
			t.Fatal(err)
		}
		p.Name, p.BaseURL = "work", api.URL+"/v1"
		s.cfgSvc.Set(config.Config{CloudProfiles: []config.CloudProfile{p}})
		got, err := s.ListCloudProfileModels(context.Background(), &proto.ListCloudProfileModelsRequest{ProfileName: "work"})
		api.Close()
		if err != nil || got.Error != "" || len(got.Models) != 1 || got.Models[0].Id != "exact-id" {
			t.Fatalf("%s/%s: %v %v", p.Flavor, p.Backend, got, err)
		}
	}
}
