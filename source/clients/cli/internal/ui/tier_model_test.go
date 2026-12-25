package ui

import (
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
	"testing"
)

func TestTierModelResolvesRawSlotWithoutFallback(t *testing.T) {
	cfg := &agentclient.Config{OpenModel: "local-default", OpenRuntime: "llama_server", ModelTiers: map[string]string{"llama_server.everyday": "local-standard"}}
	if got := tierModel(cfg, "everyday"); got != "local-standard" {
		t.Fatalf("tierModel(everyday)=%q want local-standard", got)
	}
	if got := tierModel(cfg, "most_capable"); got != "" {
		t.Fatalf("tierModel(unset tier)=%q want empty (no fallback)", got)
	}
	if got := tierModel(nil, "everyday"); got != "" {
		t.Fatalf("tierModel(nil cfg)=%q want empty", got)
	}
}

func TestResolveTierModelMapsQualityAndFallsBackToOpenModel(t *testing.T) {
	cfg := &agentclient.Config{OpenModel: "local-default", OpenRuntime: "llama_server", ModelTiers: map[string]string{
		"llama_server.everyday":     "local-standard",
		"llama_server.most_capable": "local-premium",
		"llama_server.fast_light":   "local-economy",
	}}
	cases := []struct {
		quality config.CostTier
		want    string
	}{{config.CostStandard, "local-standard"}, {config.CostPremium, "local-premium"}, {config.CostEconomy, "local-economy"}}
	for _, tc := range cases {
		if got := resolveTierModel(cfg, tc.quality); got != tc.want {
			t.Fatalf("resolveTierModel(%v)=%q want %q", tc.quality, got, tc.want)
		}
	}
	cfg.ModelTiers = nil
	if got := resolveTierModel(cfg, config.CostStandard); got != "local-default" {
		t.Fatalf("resolveTierModel fallback=%q want local-default", got)
	}
}

func TestResolveMemberModelRoutesLocalMemberAndCloudProfiles(t *testing.T) {
	cfg := &agentclient.Config{OpenModel: "local-default", OpenRuntime: "llama_server", ModelTiers: map[string]string{"llama_server.everyday": "local-standard"}}
	profiles := []agentclient.CloudProfileInfo{{Name: "first", EffectiveQualityModels: map[string]string{"standard": "primary-standard"}}}
	if got := resolveMemberModel(cfg, profiles, config.ProfileNameLocal, config.CostStandard); got != "local-standard" {
		t.Fatalf("local member=%q want local-standard", got)
	}
	if got := resolveMemberModel(cfg, profiles, "first", config.CostStandard); got != "primary-standard" {
		t.Fatalf("cloud member=%q want primary-standard", got)
	}
	if got := resolveMemberModel(cfg, profiles, "missing", config.CostStandard); got != "" {
		t.Fatalf("missing member=%q want empty", got)
	}
}
