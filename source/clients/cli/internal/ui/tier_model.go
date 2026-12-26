package ui

import (
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
)

// tierModel returns the effective model for a capability tier on the local
// (open) runtime. Slot values come from GetConfig, which reports the server's
// effective slots (override ⊕ catalog). No fallback is applied: an unset tier
// is reported as unset, which is what the Local Models tab edits. Callers that
// display what the runtime would actually serve use resolveTierModel.
func tierModel(cfg *agentclient.Config, tier string) string {
	if cfg == nil {
		return ""
	}
	return cfg.ModelTiers[activeTierKey(cfg, tier)]
}

// resolveTierModel resolves the model the local runtime serves for a quality
// (premium/standard/economy): the effective tier slot for the quality's
// capability tier, falling back to the open model — the same resolution the
// serving side applies when a tier has no override or catalog default.
func resolveTierModel(cfg *agentclient.Config, quality config.CostTier) string {
	if cfg == nil {
		return ""
	}
	if model := tierModel(cfg, string(quality.CapabilityTier())); model != "" {
		return model
	}
	return cfg.OpenModel
}

// resolveMemberModel resolves the model a destination member serves for a
// quality. The reserved "local" member binds the destination to the open
// runtime (no cloud profile ever carries that name), so it resolves through
// resolveTierModel; any other member is a cloud profile and resolves through
// its effective quality models.
func resolveMemberModel(cfg *agentclient.Config, profiles []agentclient.CloudProfileInfo, member string, quality config.CostTier) string {
	if member == config.ProfileNameLocal {
		return resolveTierModel(cfg, quality)
	}
	for _, p := range profiles {
		if p.Name == member {
			return p.EffectiveQualityModels[string(quality)]
		}
	}
	return ""
}
