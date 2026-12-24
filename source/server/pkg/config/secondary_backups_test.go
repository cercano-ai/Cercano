package config

import (
	"path/filepath"
	"testing"
)

func TestSecondaryBackupsMirrorAndFallback(t *testing.T) {
	c := routingFixture()
	// Legacy scalar-only config: the accessor falls back, the list stays nil.
	if got := c.SecondaryBackups(); len(got) != 1 || got[0] != "sb" {
		t.Fatalf("fallback: %v", got)
	}
	if c.SecondaryBackupCloudProfiles != nil {
		t.Fatal("scalar fallback materialized the list")
	}
	// Ordered list: first entry mirrors the legacy scalar.
	c.SetSecondaryBackups([]string{"sb", "sb2"})
	if got := c.SecondaryBackups(); len(got) != 2 || got[0] != "sb" || got[1] != "sb2" {
		t.Fatalf("list: %v", got)
	}
	if c.SecondaryBackupCloudProfile != "sb" {
		t.Fatal("scalar mirror lost")
	}
	if c.SecondaryBackupCloudProfiles[0] != "sb" {
		t.Fatal("list lost")
	}
	// Empty set clears both list and mirror.
	c.SetSecondaryBackups(nil)
	if c.SecondaryBackupCloudProfile != "" || len(c.SecondaryBackups()) != 0 {
		t.Fatal("clear failed")
	}
	// A legacy scalar-only config (list nil, e.g. fresh from disk) keeps the
	// scalar authoritative through the accessor.
	c = routingFixture()
	c.SetSecondaryBackups(nil)
	c.SecondaryBackupCloudProfiles = nil
	c.SecondaryBackupCloudProfile = "sb"
	if got := c.SecondaryBackups(); len(got) != 1 || got[0] != "sb" {
		t.Fatalf("fallback: %v", got)
	}
}

func TestSecondaryDestinationProfileNamesOrdering(t *testing.T) {
	c := routingFixture()
	c.CloudProfiles = append(c.CloudProfiles, CloudProfile{Name: "sb2"}, CloudProfile{Name: "sb3"})
	c.SetSecondaryBackups([]string{"sb", "sb2", "sb3"})
	got := c.DestinationProfileNames(DestinationSecondary)
	want := []string{"s", "sb", "sb2", "sb3"}
	if len(got) != len(want) {
		t.Fatalf("%v", got)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("%v", got)
		}
	}
	// Two-value API preserved: preferred + first backup.
	preferred, backup := c.DestinationProfiles(DestinationSecondary)
	if preferred != "s" || backup != "sb" {
		t.Fatalf("%q %q", preferred, backup)
	}
	// No backup configured: empty second value.
	c.SetSecondaryBackups(nil)
	if _, backup = c.DestinationProfiles(DestinationSecondary); backup != "" {
		t.Fatal("no-backup config returned a backup")
	}
}

func TestSecondarySetDestinationProfilesKeepsScalarMirror(t *testing.T) {
	c := routingFixture()
	c.CloudProfiles = append(c.CloudProfiles, CloudProfile{Name: "sb2"})
	if err := c.SetDestinationProfiles(DestinationSecondary, "s", "sb2"); err != nil {
		t.Fatal(err)
	}
	if got := c.SecondaryBackups(); len(got) != 1 || got[0] != "sb2" {
		t.Fatalf("list: %v", got)
	}
	if c.SecondaryBackupCloudProfile != "sb2" {
		t.Fatal("scalar mirror lost")
	}
	if err := c.SetDestinationProfiles(DestinationSecondary, "s", ""); err != nil {
		t.Fatal(err)
	}
	if c.SecondaryBackupCloudProfile != "" || len(c.SecondaryBackups()) != 0 {
		t.Fatal("clear failed")
	}
}

func TestSecondaryBackupsCanonicalizationDedupesPreferred(t *testing.T) {
	c := Config{CloudProfiles: []CloudProfile{
		{Name: "claude", Flavor: "messages", Route: "subscription"},
		{Name: "claude-old", Flavor: "messages", Route: "subscription"},
		{Name: "x", Provider: "deepinfra"},
	}}
	c.SecondaryCloudProfile = "claude"
	c.SetSecondaryBackups([]string{"claude-old", "claude", "x"})
	collapseLegacySubscriptionAliases(&c)
	// "claude" equals the preferred and is dropped individually; "claude-old"
	// is not a legacy alias and survives canonicalization.
	got := c.SecondaryBackups()
	if len(got) != 2 || got[0] != "claude-old" || got[1] != "x" {
		t.Fatalf("dedupe: %v", got)
	}
	if c.SecondaryBackupCloudProfile != "claude-old" {
		t.Fatal("scalar mirror lost")
	}
	// Every entry equal to the preferred profile: dropped individually,
	// never by clearing the whole list into a stale scalar.
	c = Config{CloudProfiles: []CloudProfile{
		{Name: "claude", Flavor: "messages", Route: "subscription"},
		{Name: "claude-old", Flavor: "messages", Route: "subscription"},
	}}
	c.SecondaryCloudProfile = "claude"
	c.SetSecondaryBackups([]string{"claude", "claude"})
	collapseLegacySubscriptionAliases(&c)
	if got := c.SecondaryBackups(); len(got) != 0 {
		t.Fatalf("dedupe: %v", got)
	}
	if c.SecondaryBackupCloudProfile != "" {
		t.Fatal("cleared list resurrected a scalar")
	}
}

func TestLegacySecondaryScalarRoundTrip(t *testing.T) {
	c := routingFixture() // scalar "sb", list nil
	path := filepath.Join(t.TempDir(), "config.yaml")
	if err := saveFixture(t, c, path); err != nil {
		t.Fatal(err)
	}
	got, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if got.SecondaryBackupCloudProfiles != nil {
		t.Fatalf("scalar migrated to list on load: %v", got.SecondaryBackupCloudProfiles)
	}
	if got.SecondaryBackupCloudProfile != "sb" {
		t.Fatal("scalar lost on round trip")
	}
	if v := got.SecondaryBackups(); len(v) != 1 || v[0] != "sb" {
		t.Fatalf("fallback: %v", v)
	}
}

func TestValidateRoutingSecondaryBackups(t *testing.T) {
	for _, names := range [][]string{
		{"sb", "sb"},          // duplicate
		{"missing"},           // missing profile
		{"sb", "missing"},     // missing profile after a valid entry
		{"sb", ""},            // trailing empty
		{"sb", "sb2"},         // sb2 not defined in this fixture
	} {
		c := routingFixture()
		c.CloudProfiles = append(c.CloudProfiles, CloudProfile{Name: "sb3"})
		c.SetSecondaryBackups(names)
		if err := c.ValidateRouting(); err == nil {
			t.Fatalf("accepted %v", names)
		}
	}
	// The reserved local member is exempt from profile lookups.
	c := routingFixture()
	c.SetSecondaryBackups([]string{"sb", ProfileNameLocal})
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
	c = routingFixture()
	c.SetSecondaryBackups([]string{ProfileNameLocal, ProfileNameLocal})
	if err := c.ValidateRouting(); err == nil {
		t.Fatal("accepted duplicate local secondary backups")
	}
	// A multi-entry list validates cleanly.
	c = routingFixture()
	c.CloudProfiles = append(c.CloudProfiles, CloudProfile{Name: "sb2"})
	c.SetSecondaryBackups([]string{"sb", "sb2"})
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
}
