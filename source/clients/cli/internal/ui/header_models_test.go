package ui

import (
	"cercano/source/server/pkg/agentclient"
	"testing"
)

func TestConfiguredHeaderModels(t *testing.T) {
	for _, tt := range []struct {
		name, primary, secondary, redirect, localRedirect, quality, want, wantPrimary string
		secondaryBackups                                        []string
		dropTier                                                bool
	}{
		{name: "unconfigured"},
		{name: "missing profile", secondary: "deleted"},
		{name: "independent account", secondary: "second", want: "second-standard"},
		{name: "explicit primary redirect", redirect: "primary", want: "primary-standard"},
		{name: "quality is independent of destination", redirect: "primary", quality: "economy", want: "primary-economy"},
		{name: "local redirect", redirect: "local", want: "local-standard"},
		{name: "local member without redirect", secondary: "local", want: "local-standard"},
		{name: "local member without tier override falls back to open model", secondary: "local", dropTier: true, want: "local-default"},
		{name: "local member ignores backups", secondary: "local", secondaryBackups: []string{"second"}, want: "local-standard"},
		{name: "local member honors dispatch quality economy", secondary: "local", quality: "economy", want: "local-economy"},
		{name: "local member honors dispatch quality premium", secondary: "local", quality: "premium", want: "local-premium"},
		{name: "local primary member", primary: "local", wantPrimary: "local-premium"},
		{name: "local primary member honors chat quality", primary: "local", quality: "economy", wantPrimary: "local-premium"},
		{name: "both members local", primary: "local", secondary: "local", want: "local-standard", wantPrimary: "local-premium"},
		{name: "both members local without tier overrides fall back to open model", primary: "local", secondary: "local", dropTier: true, want: "local-default", wantPrimary: "local-default"},
		{name: "transitive redirect", redirect: "local", localRedirect: "primary", want: "primary-standard"},
		{name: "redirect cycle", redirect: "local", localRedirect: "secondary"},
	} {
		t.Run(tt.name, func(t *testing.T) {
			if tt.primary == "" {
				tt.primary = "first"
			}
			if tt.wantPrimary == "" {
				tt.wantPrimary = "primary-premium"
			}
			view := agentclient.CloudProvidersView{Active: "stale", Assignments: &agentclient.RoutingAssignments{Primary: tt.primary, Secondary: tt.secondary, SecondaryBackups: tt.secondaryBackups, SecondaryRedirect: tt.redirect, LocalRedirect: tt.localRedirect, Tasks: map[string]agentclient.TaskAssignment{"dispatch": {Quality: tt.quality}}}, CustomProfiles: []agentclient.CloudProfileInfo{
				{Name: "first", EffectiveQualityModels: map[string]string{"premium": "primary-premium", "standard": "primary-standard", "economy": "primary-economy"}},
				{Name: "second", EffectiveQualityModels: map[string]string{"standard": "second-standard"}},
			}}
			cfg := &agentclient.Config{OpenModel: "local-default", OpenRuntime: "llama_server", ModelTiers: map[string]string{
				"llama_server.everyday":     "local-standard",
				"llama_server.most_capable": "local-premium",
				"llama_server.fast_light":   "local-economy",
			}}
			if tt.dropTier {
				cfg.ModelTiers = nil
			}
			primary, secondary := configuredHeaderModels(cfg, &view)
			if tt.name != "redirect cycle" && primary != tt.wantPrimary {
				t.Fatalf("primary=%q want %q", primary, tt.wantPrimary)
			}
			if secondary != tt.want {
				t.Fatalf("secondary=%q want %q", secondary, tt.want)
			}
		})
	}
}
