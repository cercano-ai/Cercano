package routingwire

import (
	"testing"

	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	pb "google.golang.org/protobuf/proto"
)

// The organizer route crosses the wire as its own task, independent of
// Compaction and Chat, and global redirects still apply on the worker side.
func TestProjectOrganizerRouteWire(t *testing.T) {
	c := config.Defaults()
	c.SecondaryRedirect = config.DestinationLocal
	c.TaskAssignments = map[config.Task]config.TaskAssignment{
		config.TaskCompaction:       {Destination: config.DestinationPrimary},
		config.TaskProjectOrganizer: {Quality: config.CostStandard},
		config.TaskChat:             {Destination: config.DestinationLocal, Quality: config.CostEconomy},
	}
	snap := Snapshot(c)
	if got := snap.Assignments.Tasks["project_organizer"]; got.GetDestination() != "" || got.GetQuality() != "standard" {
		t.Fatalf("sparse organizer wire=%v", got)
	}
	encoded, err := pb.Marshal(snap)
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
	a := got.TaskAssignment(config.TaskProjectOrganizer)
	if a != (config.TaskAssignment{Destination: config.DestinationSecondary, Quality: config.CostStandard}) {
		t.Fatalf("organizer took Compaction or Chat routing: %+v", a)
	}
	if final, err := got.ResolveDestination(a.Destination); err != nil || final != config.DestinationLocal {
		t.Fatalf("redirect=%s %v", final, err)
	}
	// Reset (absent key) stays absent across the wire.
	delete(c.TaskAssignments, config.TaskProjectOrganizer)
	got = config.Defaults()
	if err := ApplySnapshot(&got, Snapshot(c)); err != nil {
		t.Fatal(err)
	}
	if _, ok := got.TaskAssignments[config.TaskProjectOrganizer]; ok {
		t.Fatal("reset organizer re-linked to Compaction on the wire")
	}
}
