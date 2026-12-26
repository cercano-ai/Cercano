package routingwire

import (
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	pb "google.golang.org/protobuf/proto"
	"testing"
)

func TestSecondaryBackupsWireRoundTrip(t *testing.T) {
	c := config.Defaults()
	c.ActiveCloudProfile, c.BackupCloudProfile = "p", "pb"
	c.SecondaryCloudProfile = "s"
	c.SetSecondaryBackups([]string{"sb", "sb2"})
	for _, name := range []string{"p", "pb", "s", "sb", "sb2"} {
		c.CloudProfiles = append(c.CloudProfiles, config.CloudProfile{Name: name, TierOverrides: map[config.CostTier]string{config.CostPremium: name + "-text"}})
	}
	encoded, err := pb.Marshal(Snapshot(c))
	if err != nil {
		t.Fatal(err)
	}
	var wire proto.RoutingSnapshot
	if err := pb.Unmarshal(encoded, &wire); err != nil {
		t.Fatal(err)
	}
	got := config.Defaults()
	if err := ApplySnapshot(&got, &wire); err != nil {
		t.Fatal(err)
	}
	ordered := got.DestinationProfileNames(config.DestinationSecondary)
	want := []string{"s", "sb", "sb2"}
	if len(ordered) != len(want) {
		t.Fatalf("order: %v", ordered)
	}
	for i := range want {
		if ordered[i] != want[i] {
			t.Fatalf("order: %v", ordered)
		}
	}
	if got.SecondaryBackupCloudProfile != "sb" {
		t.Fatal("legacy scalar mirror lost")
	}
}

func TestSecondaryBackupsUnknownFilteringKeepsLocal(t *testing.T) {
	c := config.Config{SecondaryCloudProfile: "s", CloudProfiles: []config.CloudProfile{{Name: "s"}, {Name: "sb"}}}
	c.SetSecondaryBackups([]string{"gone", config.ProfileNameLocal, "sb"})
	assignments := Snapshot(c).Assignments
	got := assignments.SecondaryBackups
	if len(got) != 2 || got[0] != config.ProfileNameLocal || got[1] != "sb" {
		t.Fatalf("filtered: %v", got)
	}
	if assignments.SecondaryBackup != config.ProfileNameLocal {
		t.Fatalf("scalar mirror: %q", assignments.SecondaryBackup)
	}
}

func TestSecondaryBackupsLegacyScalarFallback(t *testing.T) {
	// A wire message from an older server carries only the scalar.
	c := config.Config{}
	ApplyAssignments(&c, &proto.RoutingAssignments{Secondary: "s", SecondaryBackup: "sb"})
	if v := c.SecondaryBackups(); len(v) != 1 || v[0] != "sb" {
		t.Fatalf("fallback: %v", v)
	}
	if c.SecondaryCloudProfile != "s" {
		t.Fatal("preferred lost")
	}
	// An empty draft clears the secondary list and mirror.
	ApplyAssignments(&c, &proto.RoutingAssignments{})
	if v := c.SecondaryBackups(); len(v) != 0 {
		t.Fatalf("clear: %v", v)
	}
}
