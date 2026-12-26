package ui

import (
	"strings"
	"testing"

	tea "charm.land/bubbletea/v2"
	"github.com/charmbracelet/x/ansi"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
)

func routingSelectField(t *testing.T, sp *settingsPage, key string) *form.SelectField {
	t.Helper()
	for _, sec := range sp.buildRoutingSections() {
		for _, g := range sec.Groups {
			for _, f := range g.Fields {
				if f.Key() == key {
					if sel, ok := f.(*form.SelectField); ok {
						return sel
					}
				}
			}
		}
	}
	t.Fatalf("missing select field %q", key)
	return nil
}

// routingPickerOptions opens the inline picker and returns its plain-text
// option list, leaving the field closed.
func routingPickerOptions(t *testing.T, sel *form.SelectField) string {
	t.Helper()
	sel.Update(tea.KeyPressMsg{Code: tea.KeyEnter})
	text := sel.View(true, 200, theme.NewStyles(theme.Cracker()))
	sel.Update(tea.KeyPressMsg{Code: tea.KeyEscape})
	return ansi.Strip(text)
}

func TestRoutingLocalOptionListedInAccountSelects(t *testing.T) {
	sp := cloudSamplePage()
	sp.cloudView.Assignments = &agentclient.RoutingAssignments{Primary: "work-openai", Secondary: "missing-account"}
	sp.routingDraft = nil

	primary := routingSelectField(t, sp, "routing-primary")
	if view := routingPickerOptions(t, primary); !strings.Contains(view, "Local (open runtime)") {
		t.Fatalf("primary select missing Local option: %s", view)
	}

	secondary := routingSelectField(t, sp, "routing-secondary")
	secondaryView := routingPickerOptions(t, secondary)
	if !strings.Contains(secondaryView, "Local (open runtime)") {
		t.Fatalf("secondary select missing Local option: %s", secondaryView)
	}
	if !strings.Contains(secondaryView, "missing-account (unavailable)") {
		t.Fatalf("secondary select missing unavailable marker: %s", secondaryView)
	}

	add := routingSelectField(t, sp, "routing-primary-backup-add")
	if add.Label() != "Add provider" {
		t.Fatalf("add-control label = %q, want \"Add provider\"", add.Label())
	}
	addView := routingPickerOptions(t, add)
	if !strings.Contains(addView, "Local (open runtime)") {
		t.Fatalf("add select missing Local option: %s", addView)
	}
	if strings.Contains(addView, "local (unavailable)") {
		t.Fatalf("local marked unavailable in add select: %s", addView)
	}
	if strings.Contains(addView, "work-openai") {
		t.Fatalf("add select offers the current primary: %s", addView)
	}
}

func TestRoutingLocalAddExcludedAndDuplicateRejected(t *testing.T) {
	sp := cloudSamplePage()
	attachRoutingAutosaveAgent(t, sp)
	sp.profiles = []agentclient.CloudProfileInfo{{Name: "a", Provider: "openai"}, {Name: "b", Provider: "openai"}}
	sp.cloudView.Assignments = &agentclient.RoutingAssignments{Primary: "a"}
	sp.routingDraft = nil

	if _, _, err := sp.commitRouting("routing-primary-backup-add", "local"); err != nil {
		t.Fatal(err)
	}
	if got := sp.routingDraft.PrimaryBackupAccounts(); len(got) != 1 || got[0] != "local" {
		t.Fatalf("local backup not accepted: %v", got)
	}
	add := routingSelectField(t, sp, "routing-primary-backup-add")
	if view := routingPickerOptions(t, add); strings.Contains(view, "Local (open runtime)") {
		t.Fatalf("add select offered local twice: %s", view)
	}
	if _, _, err := sp.commitRouting("routing-primary-backup-add", "local"); err == nil {
		t.Fatal("duplicate local backup allowed")
	}
	if _, _, err := sp.commitRouting("routing-primary", "local"); err == nil {
		t.Fatal("primary set to its own local backup")
	}
}

func TestRoutingLocalCommitAutosaves(t *testing.T) {
	sp := draftTestPage()
	stub := attachRoutingAutosaveAgent(t, sp)
	commit := func(field, value string) {
		t.Helper()
		if _, _, err := sp.commitRouting(field, value); err != nil {
			t.Fatal(err)
		}
	}
	commit("routing-primary", "local")
	commit("routing-secondary", "local")
	commit("routing-primary-backup-add", "work-openai")
	var saved *proto.RoutingAssignments
	for i := 0; i < 3; i++ {
		select {
		case req := <-stub.requests:
			saved = req
		default:
			t.Fatalf("only %d auto-saves sent", i)
		}
	}
	if saved.Primary != "local" || saved.Secondary != "local" || len(saved.PrimaryBackups) != 1 || saved.PrimaryBackups[0] != "work-openai" {
		t.Fatalf("local routing not saved: %+v", saved)
	}
	a := sp.cloudView.Assignments
	if a.Primary != "local" || a.Secondary != "local" || len(a.PrimaryBackupAccounts()) != 1 || a.PrimaryBackupAccounts()[0] != "work-openai" {
		t.Fatalf("local routing baseline lost: %+v", a)
	}
}
