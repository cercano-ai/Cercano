package profilechain

import (
	"context"
	"testing"

	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/config"
)

func TestSecondaryChainOrderedFailover(t *testing.T) {
	c := config.Config{SecondaryCloudProfile: "s", CloudProfiles: []config.CloudProfile{
		{Name: "s", TierOverrides: map[config.CostTier]string{config.CostPremium: "preferred"}},
		{Name: "sb1", TierOverrides: map[config.CostTier]string{config.CostPremium: "backup-one"}},
		{Name: "sb2", TierOverrides: map[config.CostTier]string{config.CostPremium: "backup-two"}},
	}}
	c.SetSecondaryBackups([]string{"sb1", "sb2"})
	failAll, backup, backup2 := &capture{}, &capture{}, &capture{}
	failAll.fail = true
	backup.fail = true
	chain, err := Build(c, config.DestinationSecondary, func(p config.CloudProfile) (inference.Provider, error) {
		if p.Name == "s" {
			return failAll, nil
		}
		if p.Name == "sb1" {
			return backup, nil
		}
		return backup2, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	// The preferred is healthy at routing time, so the startup target stays on it.
	target := inference.TargetForCall(chain, inference.Call{Tier: "most_capable"})
	if target.Profile != "s" || target.Model != "preferred" {
		t.Fatalf("startup target=%+v", target)
	}
	// Under load the preferred fails, then sb1 fails, then sb2 serves.
	response, err := chain.Chat(context.Background(), inference.Call{Tier: "most_capable"})
	if err != nil || len(failAll.calls) != 1 || len(backup.calls) != 1 {
		t.Fatalf("first failover: %+v err=%v", response, err)
	}
	if backup.calls[0].Model != "backup-one" {
		t.Fatalf("first backup model: %q", backup.calls[0].Model)
	}
	if response.Route.Profile != "sb2" || response.Route.Model != "backup-two" {
		t.Fatalf("nested failover route: %+v", response.Route)
	}
	if len(backup2.calls) != 1 || backup2.calls[0].Model != "backup-two" {
		t.Fatalf("second backup calls: %+v", backup2.calls)
	}
}

func TestSecondaryChainKeepsOrderWithoutFailover(t *testing.T) {
	c := config.Config{SecondaryCloudProfile: "s", CloudProfiles: []config.CloudProfile{
		{Name: "s", TierOverrides: map[config.CostTier]string{config.CostPremium: "preferred"}},
		{Name: "sb1", TierOverrides: map[config.CostTier]string{config.CostPremium: "backup-one"}},
		{Name: "sb2", TierOverrides: map[config.CostTier]string{config.CostPremium: "backup-two"}},
	}}
	c.SetSecondaryBackups([]string{"sb1", "sb2"})
	primary, backup, backup2 := &capture{}, &capture{}, &capture{}
	chain, err := Build(c, config.DestinationSecondary, func(p config.CloudProfile) (inference.Provider, error) {
		if p.Name == "s" {
			return primary, nil
		}
		if p.Name == "sb1" {
			return backup, nil
		}
		return backup2, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	response, err := chain.Chat(context.Background(), inference.Call{Tier: "most_capable"})
	if err != nil || len(primary.calls) != 1 || len(backup.calls) != 0 || len(backup2.calls) != 0 {
		t.Fatalf("healthy route: %+v err=%v", response, err)
	}
	if response.Route.Profile != "s" || response.Route.Model != "preferred" {
		t.Fatalf("healthy route: %+v", response.Route)
	}
}

func TestSecondaryChainLocalBackupUsable(t *testing.T) {
	c := config.Config{SecondaryCloudProfile: "s", CloudProfiles: []config.CloudProfile{
		{Name: "s", TierOverrides: map[config.CostTier]string{config.CostPremium: "preferred"}},
	}}
	c.SetSecondaryBackups([]string{config.ProfileNameLocal})
	failAll, local := &capture{}, &capture{}
	failAll.fail = true
	chain, err := BuildWithOpen(c, config.DestinationSecondary, func(p config.CloudProfile) (inference.Provider, error) {
		if p.Name == "s" {
			return failAll, nil
		}
		return local, nil
	}, func() (inference.Provider, func(string) string, error) {
		return local, func(tier string) string {
			if tier == "most_capable" {
				return "local-model"
			}
			return ""
		}, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	response, err := chain.Chat(context.Background(), inference.Call{Tier: "most_capable"})
	if err != nil || len(failAll.calls) != 1 || len(local.calls) != 1 {
		t.Fatalf("local failover: %+v err=%v", response, err)
	}
	if response.Route.Profile != "local" || response.Route.Model != "local-model" {
		t.Fatalf("local route: %+v", response.Route)
	}
}
