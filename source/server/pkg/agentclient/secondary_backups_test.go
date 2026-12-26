package agentclient

import (
	"cercano/source/server/pkg/proto"
	"testing"
)

func TestSecondaryBackupAccountsRoundTrip(t *testing.T) {
	a := &RoutingAssignments{Secondary: "s", SecondaryBackups: []string{"sb", "sb2"}}
	clone := a.Clone()
	if v := clone.SecondaryBackupAccounts(); len(v) != 2 || v[0] != "sb" || v[1] != "sb2" {
		t.Fatalf("clone list: %v", v)
	}
	clone.SecondaryBackups[0] = "changed"
	if a.SecondaryBackups[0] != "sb" {
		t.Fatal("clone aliases caller list")
	}
	clone.SecondaryBackups[0] = "sb"
	wire := assignmentsToProto(clone)
	if len(wire.SecondaryBackups) != 2 || wire.SecondaryBackups[1] != "sb2" {
		t.Fatalf("wire list: %v", wire.SecondaryBackups)
	}
	got := assignmentsFromProto(wire)
	if v := got.SecondaryBackupAccounts(); len(v) != 2 || v[0] != "sb" || v[1] != "sb2" {
		t.Fatalf("round trip: %v", v)
	}
	if got.SecondaryBackup != "sb" {
		t.Fatal("legacy scalar mirror lost")
	}
	// Legacy scalar-only wire messages still resolve.
	legacy := assignmentsFromProto(&proto.RoutingAssignments{Secondary: "s", SecondaryBackup: "sb"})
	if v := legacy.SecondaryBackupAccounts(); len(v) != 1 || v[0] != "sb" {
		t.Fatalf("legacy fallback: %v", v)
	}
	// Explicit clear must not resurrect the scalar.
	got.SetSecondaryBackupAccounts(nil)
	cleared := assignmentsToProto(got)
	if len(cleared.SecondaryBackups) != 0 || cleared.SecondaryBackup != "" {
		t.Fatalf("clear: %v %q", cleared.SecondaryBackups, cleared.SecondaryBackup)
	}
}
