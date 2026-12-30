package server

import (
	"context"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"

	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/accountidentity"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
)

// The desktop saves quality choices with only a name and model_choices. That
// must leave the connection, identity, credential and every reference alone.
func TestUpsertCloudProfileChoicesOnlyPreservesAccount(t *testing.T) {
	credentialtest.Enable(t)
	s, _ := newTestServer()
	before := config.CloudProfile{
		Name: "work", Flavor: "messages", Route: "direct", Provider: "anthropic", BaseURL: "https://example.invalid",
		SourceConnectionID: "connection-1", AccountIdentity: accountidentity.Identity{Email: "a@example.invalid"},
		TierOverrides: map[config.CostTier]string{config.CostEconomy: "small"}, ImageModel: "image",
	}
	s.cfgSvc.Set(config.Config{
		CloudProfiles:      []config.CloudProfile{before, {Name: "other", Flavor: "messages"}},
		ActiveCloudProfile: "other", SecondaryCloudProfile: "work",
	})
	store := secrets.NewMemory()
	s.cfgSvc.SetSecrets(store)
	for _, name := range []string{"work", "other"} {
		if err := store.Set(name, "key-"+name); err != nil {
			t.Fatal(err)
		}
	}

	resp, err := s.UpsertCloudProfile(context.Background(), &proto.UpsertCloudProfileRequest{Name: "work",
		ModelChoices: &proto.ProfileModelChoices{TierOverrides: map[string]string{"economy": "small", "premium": "large"}, ImageModel: "image"}})
	if err != nil || !resp.GetOk() {
		t.Fatalf("upsert: %v %v", resp, err)
	}
	want := before.Clone()
	want.TierOverrides[config.CostPremium] = "large"
	c := s.cfgSvc.Get()
	if got, _ := c.Profile("work"); !reflect.DeepEqual(got, want) {
		t.Fatalf("got %+v, want %+v", got, want)
	}
	if c.ActiveCloudProfile != "other" || c.SecondaryCloudProfile != "work" {
		t.Fatalf("references changed: %+v", c)
	}
	if key, _ := store.Get("work"); key != "key-work" {
		t.Fatal("credential changed")
	}

	// A profile removed by another client must not be recreated by a choices edit.
	resp, err = s.UpsertCloudProfile(context.Background(), &proto.UpsertCloudProfileRequest{Name: "gone",
		ModelChoices: &proto.ProfileModelChoices{TierOverrides: map[string]string{"premium": "large"}}})
	if err != nil || resp.GetOk() {
		t.Fatalf("missing profile accepted: %v %v", resp, err)
	}
	if _, exists := s.cfgSvc.Get().Profile("gone"); exists {
		t.Fatal("missing profile was created")
	}
}

func label(v string) *string { return &v }

// Renaming changes only the display name. The profile name still keys the
// credential and every route, and the label survives a restart.
func TestUpsertCloudProfileRenameChangesOnlyLabel(t *testing.T) {
	credentialtest.Enable(t)
	s, router := newTestServer()
	path := filepath.Join(t.TempDir(), "config.yaml")
	if err := s.cfgSvc.SetPath(path); err != nil {
		t.Fatal(err)
	}
	before := config.CloudProfile{Name: "work", Flavor: "messages", Route: "direct", Provider: "anthropic",
		TierOverrides: map[config.CostTier]string{config.CostPremium: "large"}, ImageModel: "image"}
	base, err := config.Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if err := s.cfgSvc.Set(config.Config{
		CloudProfiles:      []config.CloudProfile{before, {Name: "other", Flavor: "messages", Label: "Studio"}},
		ActiveCloudProfile: "work", SecondaryCloudProfile: "other", SecondaryBackupCloudProfile: "work",
	}.WithSnapshot(base.Snapshot())); err != nil {
		t.Fatal(err)
	}
	store := secrets.NewMemory()
	s.cfgSvc.SetSecrets(store)
	if err := store.Set("work", "key-work"); err != nil {
		t.Fatal(err)
	}
	rename := func(value string) *proto.UpsertCloudProfileResponse {
		t.Helper()
		resp, err := s.UpsertCloudProfile(context.Background(), &proto.UpsertCloudProfileRequest{Name: "work", ProfileLabel: label(value)})
		if err != nil {
			t.Fatal(err)
		}
		return resp
	}

	router.last = nil
	if resp := rename("  Client A\n"); !resp.GetOk() {
		t.Fatal(resp)
	}
	if router.last != nil {
		t.Fatal("rename rebuilt the running provider")
	}
	want := before.Clone()
	want.Label = "Client A"
	c := s.cfgSvc.Get()
	if got, _ := c.Profile("work"); !got.Equal(want) {
		t.Fatalf("got %+v, want %+v", got, want)
	}
	if c.ActiveCloudProfile != "work" || c.SecondaryCloudProfile != "other" || c.SecondaryBackupCloudProfile != "work" {
		t.Fatalf("references changed: %+v", c)
	}
	if key, _ := store.Get("work"); key != "key-work" {
		t.Fatal("credential changed")
	}
	saved, err := os.ReadFile(path)
	if err != nil || !strings.Contains(string(saved), "label: Client A") {
		t.Fatalf("label not persisted: %v", err)
	}

	for _, taken := range []string{"OTHER", "studio", "Local"} {
		if rename(taken).GetOk() {
			t.Errorf("accepted %q", taken)
		}
	}
	// Edits from clients that do not send a label keep it.
	if resp, err := s.UpsertCloudProfile(context.Background(), &proto.UpsertCloudProfileRequest{Name: "work", ModelChoices: premiumChoices("next")}); err != nil || !resp.GetOk() {
		t.Fatal(resp, err)
	}
	listed, err := s.GetCloudProfiles(context.Background(), &proto.GetCloudProfilesRequest{})
	if err != nil || listed.Profiles[0].GetProfileLabel() != "Client A" || !listed.Profiles[0].GetHasKey() {
		t.Fatalf("%v %v", listed, err)
	}
	// The profile name restores the default.
	if resp := rename("work"); !resp.GetOk() {
		t.Fatal(resp)
	}
	if got, _ := s.cfgSvc.Get().Profile("work"); got.Label != "" {
		t.Fatalf("label %q", got.Label)
	}
}
