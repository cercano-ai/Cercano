package config

import (
	"math"
	"path/filepath"
	"testing"
)

func TestDelegationExtensionsSavedPolicy(t *testing.T) {
	if (DelegationConfig{}).Extensions.Enabled || (DelegationExtensions{}).Multiplier() != 5 {
		t.Fatal("defaults changed")
	}
	for _, multiplier := range []int64{-1, math.MaxInt64} {
		c := DelegationConfig{Extensions: DelegationExtensions{LifetimeMultiplier: multiplier}}
		if c.Validate() == nil {
			t.Fatalf("invalid multiplier accepted: %d", multiplier)
		}
	}
	path := filepath.Join(t.TempDir(), "config.yaml")
	c, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	c.Delegation.Extensions = DelegationExtensions{Enabled: true, LifetimeMultiplier: 3}
	if err := c.Delegation.Validate(); err != nil {
		t.Fatal(err)
	}
	if err := Save(c, path); err != nil {
		t.Fatal(err)
	}
	got, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if got.Delegation.Extensions != c.Delegation.Extensions {
		t.Fatalf("roundtrip: %+v", got.Delegation.Extensions)
	}
}
