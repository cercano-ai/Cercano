package config

import (
	"os"
	"path/filepath"
	"testing"

	"gopkg.in/yaml.v3"
)

// isolateHome keeps every Load/Save under a synthetic HOME; no real config.
func isolateHome(t *testing.T) string {
	t.Helper()
	dir := t.TempDir()
	t.Setenv("HOME", dir)
	t.Setenv("XDG_CONFIG_HOME", filepath.Join(dir, ".config"))
	return dir
}

func writeOrganizerFixture(t *testing.T, body string) string {
	t.Helper()
	p := filepath.Join(isolateHome(t), "config.yaml")
	if err := os.WriteFile(p, []byte(body), 0o600); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestProjectOrganizerTaskDefaults(t *testing.T) {
	task := Task("project_organizer")
	if task != TaskProjectOrganizer || !ValidTask(task) {
		t.Fatal("project organizer is missing from task routing")
	}
	defs := TaskDefinitions()
	for i, d := range defs {
		if d.Task == TaskCompaction {
			if i+1 >= len(defs) || defs[i+1].Task != TaskProjectOrganizer || defs[i+1].Label != "Project organizer" {
				t.Fatalf("organizer not registered beside Compaction: %+v", defs)
			}
		}
	}
	if got := (Config{}).TaskAssignment(task); got != (TaskAssignment{DestinationSecondary, CostEconomy}) || got != (Config{}).TaskAssignment(TaskCompaction) {
		t.Fatalf("default=%+v", got)
	}
}

func TestProjectOrganizerCopiesCompactionOnce(t *testing.T) {
	p := writeOrganizerFixture(t, "task_assignments: {compaction: {destination: local, quality: premium}}\n")
	c, err := Load(p)
	if err != nil {
		t.Fatal(err)
	}
	if got := c.TaskAssignment(TaskProjectOrganizer); got != (TaskAssignment{DestinationLocal, CostPremium}) {
		t.Fatalf("organizer not seeded from saved Compaction: %+v", got)
	}
	if !c.ProjectOrganizerRouteSeeded {
		t.Fatal("seed marker not set")
	}
	// Sparse overrides copy as-is; defaults are not materialized.
	p2 := writeOrganizerFixture(t, "task_assignments: {compaction: {quality: standard}}\n")
	c2, err := Load(p2)
	if err != nil {
		t.Fatal(err)
	}
	if got := c2.TaskAssignments[TaskProjectOrganizer]; got != (TaskAssignment{Quality: CostStandard}) {
		t.Fatalf("sparse copy=%+v", got)
	}

	// Edit Compaction and reset organizer, save, restart: no relink or recopy.
	if err := c.SetTaskAssignment(TaskCompaction, &TaskAssignment{Destination: DestinationPrimary}); err != nil {
		t.Fatal(err)
	}
	if got := c.TaskAssignment(TaskProjectOrganizer); got != (TaskAssignment{DestinationLocal, CostPremium}) {
		t.Fatalf("Compaction edit relinked organizer: %+v", got)
	}
	if err := c.SetTaskAssignment(TaskProjectOrganizer, nil); err != nil {
		t.Fatal(err)
	}
	if err := Save(c, p); err != nil {
		t.Fatal(err)
	}
	for restart := 0; restart < 2; restart++ {
		again, err := Load(p)
		if err != nil {
			t.Fatal(err)
		}
		if _, ok := again.TaskAssignments[TaskProjectOrganizer]; ok {
			t.Fatalf("restart %d re-copied Compaction overrides: %+v", restart, again.TaskAssignments)
		}
		if again.TaskAssignment(TaskProjectOrganizer) != (TaskAssignment{DestinationSecondary, CostEconomy}) {
			t.Fatal("reset organizer lost defaults")
		}
		if again.TaskAssignment(TaskCompaction) != (TaskAssignment{DestinationPrimary, CostEconomy}) {
			t.Fatal("Compaction edit lost")
		}
		if err := Save(again, p); err != nil {
			t.Fatal(err)
		}
	}
}

func TestProjectOrganizerExplicitChoiceWins(t *testing.T) {
	p := writeOrganizerFixture(t, "task_assignments:\n  compaction: {destination: local, quality: premium}\n  project_organizer: {destination: primary}\n")
	c, err := Load(p)
	if err != nil {
		t.Fatal(err)
	}
	if got := c.TaskAssignments[TaskProjectOrganizer]; got != (TaskAssignment{Destination: DestinationPrimary}) {
		t.Fatalf("explicit organizer choice replaced or merged: %+v", got)
	}
	if !c.ProjectOrganizerRouteSeeded {
		t.Fatal("seed marker not set")
	}
}

func TestProjectOrganizerSeedIsNotRepeatedAfterMarker(t *testing.T) {
	// A saved marker means initialization already ran, even with no organizer key.
	p := writeOrganizerFixture(t, "project_organizer_route_seeded: true\ntask_assignments: {compaction: {destination: local}}\n")
	c, err := Load(p)
	if err != nil {
		t.Fatal(err)
	}
	if _, ok := c.TaskAssignments[TaskProjectOrganizer]; ok {
		t.Fatal("marker ignored; Compaction re-copied")
	}
	// No file and no Compaction override: nothing copied; marker still set
	// so a later Compaction edit is never copied on a future restart.
	missing := filepath.Join(isolateHome(t), "absent.yaml")
	fresh, err := Load(missing)
	if err != nil {
		t.Fatal(err)
	}
	if !fresh.ProjectOrganizerRouteSeeded || len(fresh.TaskAssignments) != 0 {
		t.Fatalf("fresh=%v %+v", fresh.ProjectOrganizerRouteSeeded, fresh.TaskAssignments)
	}
}

func TestProjectOrganizerMarkerSurvivesSetupReset(t *testing.T) {
	isolateHome(t)
	out, err := ResetSetupYAML([]byte("project_organizer_route_seeded: true\ntask_assignments: {compaction: {destination: local}, project_organizer: {destination: primary}}\n"))
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := yaml.Unmarshal(out, &m); err != nil {
		t.Fatal(err)
	}
	if m["project_organizer_route_seeded"] != true {
		t.Fatalf("setup reset dropped the seed marker: %s", out)
	}
	// Setup reset clears task_assignments; a later Compaction edit must not be copied.
	m["task_assignments"] = map[string]any{"compaction": map[string]any{"destination": "local"}}
	b, err := yaml.Marshal(m)
	if err != nil {
		t.Fatal(err)
	}
	c, err := Load(writeOrganizerFixture(t, string(b)))
	if err != nil {
		t.Fatal(err)
	}
	if _, ok := c.TaskAssignments[TaskProjectOrganizer]; ok {
		t.Fatal("reset caused a re-copy")
	}
}

func TestProjectOrganizerRedirectsAndForegroundIndependence(t *testing.T) {
	c := Config{
		SecondaryRedirect: DestinationLocal,
		TaskAssignments:   map[Task]TaskAssignment{TaskChat: {DestinationLocal, CostEconomy}},
	}
	before := c.TaskAssignment(TaskProjectOrganizer)
	if before != (TaskAssignment{DestinationSecondary, CostEconomy}) {
		t.Fatalf("foreground chat selection influenced organizer: %+v", before)
	}
	final, err := c.ResolveDestination(c.TaskAssignment(TaskProjectOrganizer).Destination)
	if err != nil || final != DestinationLocal {
		t.Fatalf("global redirect not applied: %s %v", final, err)
	}
	c.LocalRedirect = DestinationPrimary
	final, err = c.ResolveDestination(c.TaskAssignment(TaskProjectOrganizer).Destination)
	if err != nil || final != DestinationPrimary {
		t.Fatalf("chained redirect=%s %v", final, err)
	}
	// Chat edits after the seed never move the organizer.
	c.TaskAssignments[TaskChat] = TaskAssignment{DestinationPrimary, CostPremium}
	if c.TaskAssignment(TaskProjectOrganizer) != before {
		t.Fatal("chat edit moved organizer")
	}
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
}
