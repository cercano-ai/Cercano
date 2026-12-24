package ui

import (
	"strings"
	"testing"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/server/pkg/agentclient"
)

// secondaryBackupsTestPage builds a routing page with a Secondary account, two
// ordered secondary backups, and a live autosave agent. "local" is the reserved
// profileLocal value, so it exercises the open-runtime path.
func secondaryBackupsTestPage(t *testing.T) (*settingsPage, *routingAutosaveServer) {
	t.Helper()
	sp := cloudSamplePage()
	stub := attachRoutingAutosaveAgent(t, sp)
	sp.profiles = append(sp.profiles,
		agentclient.CloudProfileInfo{Name: "team", Flavor: "chat_completions", HasKey: true},
		agentclient.CloudProfileInfo{Name: "shared", Flavor: "chat_completions", HasKey: true})
	sp.cloudView.Assignments = &agentclient.RoutingAssignments{
		Primary:          "work-openai",
		PrimaryBackups:   []string{"shared"},
		Secondary:        "team",
		SecondaryBackups: []string{"local", "work-openai"},
	}
	sp.routingDraft = nil
	return sp, stub
}

func secondaryBackupsField(t *testing.T, sp *settingsPage, key string) form.Field {
	t.Helper()
	for _, sec := range sp.buildRoutingSections() {
		for _, g := range sec.Groups {
			for _, f := range g.Fields {
				if f.Key() == key {
					return f
				}
			}
		}
	}
	t.Fatalf("missing field %q", key)
	return nil
}

func TestSecondaryBackupsRenderOrderedRowsAndAddSelect(t *testing.T) {
	sp, _ := secondaryBackupsTestPage(t)
	var keys []string
	for _, sec := range sp.buildRoutingSections() {
		for _, g := range sec.Groups {
			if g.Title != "Secondary" {
				continue
			}
			for _, f := range g.Fields {
				keys = append(keys, f.Key())
			}
		}
	}
	want := []string{
		"routing-secondary", "routing-secondary-down", "routing-secondary-remove",
		"routing-secondary-backup-0", "routing-secondary-backup-0-up", "routing-secondary-backup-0-down", "routing-secondary-backup-0-remove",
		"routing-secondary-backup-1", "routing-secondary-backup-1-up", "routing-secondary-backup-1-down", "routing-secondary-backup-1-remove",
		"routing-secondary-backup-add", "routing-secondary-redirect",
	}
	if strings.Join(keys, ",") != strings.Join(want, ",") {
		t.Fatalf("secondary fields = %v, want %v", keys, want)
	}

	row, ok := secondaryBackupsField(t, sp, "routing-secondary-backup-0").(*form.SelectField)
	if !ok || row.Display() != "Local (open runtime)" {
		t.Fatalf("first backup row not local: %#v", secondaryBackupsField(t, sp, "routing-secondary-backup-0"))
	}
	add := routingSelectField(t, sp, "routing-secondary-backup-add")
	if add.Label() != "Add provider" {
		t.Fatalf("add-control label = %q, want \"Add provider\"", add.Label())
	}
	addView := routingPickerOptions(t, add)
	if strings.Contains(addView, "Local (open runtime)") {
		t.Fatalf("add select offered local though it is already a backup: %s", addView)
	}
	if strings.Contains(addView, "team") {
		t.Fatalf("add select offers the Secondary account: %s", addView)
	}
	if strings.Contains(addView, "work-openai") {
		t.Fatalf("add select offers an existing secondary backup: %s", addView)
	}
	if !strings.Contains(addView, "Choose account…") || !strings.Contains(addView, "shared") {
		t.Fatalf("add select missing empty and remaining options: %s", addView)
	}
}

func TestSecondaryBackupsAddAppendsAndCommits(t *testing.T) {
	sp, stub := secondaryBackupsTestPage(t)
	if _, _, err := sp.commitRouting("routing-secondary-backup-add", "shared"); err != nil {
		t.Fatal(err)
	}
	got := sp.routingDraft.SecondaryBackupAccounts()
	if len(got) != 3 || got[0] != "local" || got[1] != "work-openai" || got[2] != "shared" {
		t.Fatalf("append not committed to draft: %v", got)
	}
	select {
	case req := <-stub.requests:
		if len(req.SecondaryBackups) != 3 || req.SecondaryBackups[2] != "shared" || req.SecondaryBackup != "local" {
			t.Fatalf("saved request missing secondary backups: %+v", req)
		}
	default:
		t.Fatal("add did not auto-save")
	}

	// Adding with an empty Secondary account promotes into the main slot.
	sp.routingDraft.Secondary = ""
	sp.routingDraft.SecondaryBackups = nil
	sp.routingDraft.SecondaryBackup = ""
	if _, _, err := sp.commitRouting("routing-secondary-backup-add", "local"); err != nil {
		t.Fatal(err)
	}
	if sp.routingDraft.Secondary != "local" || len(sp.routingDraft.SecondaryBackupAccounts()) != 0 {
		t.Fatalf("add did not promote into empty Secondary: %+v", sp.routingDraft)
	}
}

func TestSecondaryBackupsReorderPromoteAndRemove(t *testing.T) {
	sp, _ := secondaryBackupsTestPage(t)
	sp.ensureRoutingDraft()
	sp.routingDraft.SecondaryBackups = []string{"local", "work-openai", "shared"}
	sp.routingDraft.SecondaryBackup = "local"

	// Move the middle backup up.
	if _, _, err := sp.commitRouting("routing-secondary-backup-1-up", ""); err != nil {
		t.Fatal(err)
	}
	if got := sp.routingDraft.SecondaryBackupAccounts(); len(got) != 3 || got[0] != "work-openai" || got[1] != "local" {
		t.Fatalf("up reorder failed: %v", got)
	}
	// Down on the last row is a no-op.
	if _, _, err := sp.commitRouting("routing-secondary-backup-2-down", ""); err != nil {
		t.Fatal(err)
	}
	if got := sp.routingDraft.SecondaryBackupAccounts(); got[1] != "local" || got[2] != "shared" {
		t.Fatalf("down on last row changed order: %v", got)
	}
	// Up from the first row promotes into the Secondary slot, shifting the
	// previous Secondary into the first backup row.
	if _, _, err := sp.commitRouting("routing-secondary-backup-0-up", ""); err != nil {
		t.Fatal(err)
	}
	if sp.routingDraft.Secondary != "work-openai" {
		t.Fatalf("promote did not set Secondary: %q", sp.routingDraft.Secondary)
	}
	if got := sp.routingDraft.SecondaryBackupAccounts(); len(got) != 3 || got[0] != "team" || got[1] != "local" || got[2] != "shared" {
		t.Fatalf("displaced Secondary not kept: %v", got)
	}
	// Down on the main account moves it back into the list.
	if _, _, err := sp.commitRouting("routing-secondary-down", ""); err != nil {
		t.Fatal(err)
	}
	if sp.routingDraft.Secondary != "team" {
		t.Fatalf("main down did not demote: %q", sp.routingDraft.Secondary)
	}
	if got := sp.routingDraft.SecondaryBackupAccounts(); len(got) != 3 || got[0] != "work-openai" || got[1] != "local" {
		t.Fatalf("demote misplaced accounts: %v", got)
	}
	// Remove the first backup row.
	if _, _, err := sp.commitRouting("routing-secondary-backup-0-remove", ""); err != nil {
		t.Fatal(err)
	}
	if got := sp.routingDraft.SecondaryBackupAccounts(); len(got) != 2 || got[0] != "local" || got[1] != "shared" {
		t.Fatalf("remove failed: %v", got)
	}
	// An out-of-range position is rejected.
	if _, _, err := sp.commitRouting("routing-secondary-backup-2-remove", ""); err == nil {
		t.Fatal("out-of-range remove accepted")
	}
}

func TestSecondaryBackupsRejectDuplicatesAndSelf(t *testing.T) {
	sp, _ := secondaryBackupsTestPage(t)
	sp.ensureRoutingDraft()
	if _, _, err := sp.commitRouting("routing-secondary", "local"); err == nil {
		t.Fatal("Secondary set to its own backup accepted")
	}
	if _, _, err := sp.commitRouting("routing-secondary-backup-add", "team"); err == nil {
		t.Fatal("Secondary added as its own backup accepted")
	}
	if _, _, err := sp.commitRouting("routing-secondary-backup-1", "local"); err == nil {
		t.Fatal("duplicate backup accepted")
	}
	if _, _, err := sp.commitRouting("routing-secondary-backup-add", "missing-account"); err == nil {
		t.Fatal("unconfigured account accepted")
	}
	// The open runtime stays available and replace is allowed for configured
	// accounts.
	if _, _, err := sp.commitRouting("routing-secondary-backup-add", "shared"); err != nil {
		t.Fatalf("local/configured add rejected: %v", err)
	}
}
