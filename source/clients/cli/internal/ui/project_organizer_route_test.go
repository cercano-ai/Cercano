package ui

import (
	"testing"

	"cercano/source/server/pkg/config"
)

// Project organizer is its own Routing row: editing Compaction or Chat never moves
// it, reset removes only its override, and the global Secondary redirect applies.
func TestRoutingProjectOrganizerRowIsIndependent(t *testing.T) {
	sp := draftTestPage()
	attachRoutingAutosaveAgent(t, sp)
	sp.scope = scopeRouting
	if a := sp.routingConfig().TaskAssignment(config.TaskProjectOrganizer); a != (config.TaskAssignment{Destination: config.DestinationSecondary, Quality: config.CostEconomy}) {
		t.Fatalf("default=%+v", a)
	}
	for _, edit := range [][2]string{
		{"routing-task-compaction-destination", "local"},
		{"routing-task-compaction-quality", "premium"},
		{"routing-task-chat-destination", "local"},
		{"routing-secondary-redirect", "local"},
	} {
		if _, _, err := sp.onCommit(edit[0], edit[1]); err != nil {
			t.Fatal(edit, err)
		}
	}
	if _, ok := sp.routingDraft.Tasks[string(config.TaskProjectOrganizer)]; ok {
		t.Fatal("Compaction or Chat edit linked the organizer route")
	}
	c := sp.routingConfig()
	a := c.TaskAssignment(config.TaskProjectOrganizer)
	if final, err := c.ResolveDestination(a.Destination); err != nil || final != config.DestinationLocal {
		t.Fatalf("redirect=%s %v", final, err)
	}
	if _, _, err := sp.onCommit("routing-task-project_organizer-quality", "standard"); err != nil {
		t.Fatal(err)
	}
	if got := sp.routingDraft.Tasks["project_organizer"]; got.Quality != "standard" || sp.routingDraft.Tasks["compaction"].Quality != "premium" {
		t.Fatalf("organizer=%+v compaction=%+v", got, sp.routingDraft.Tasks["compaction"])
	}
	sp.onCommit("routing-task-project_organizer-reset", "")
	if _, ok := sp.routingDraft.Tasks["project_organizer"]; ok {
		t.Fatal("reset kept organizer override")
	}
	if sp.routingDraft.Tasks["compaction"].Destination != "local" {
		t.Fatal("organizer reset touched Compaction")
	}
}
