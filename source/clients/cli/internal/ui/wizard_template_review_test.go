package ui

import (
	"cercano/source/clients/cli/internal/wizard"
	"cercano/source/server/pkg/agentclient"
	"github.com/charmbracelet/x/ansi"
	"strings"
	"testing"
)

func TestWizardPreferenceScreenOffersResourceConfigurations(t *testing.T) {
	// The retired locus template screen is gone: the configuration step is
	// driven by discovered resources alone, and the recommended
	// configuration is annotated on the row.
	stub, client := newScenario(t)
	stub.mu.Lock()
	stub.profiles = append(stub.profiles, resourceAccount("claude", "anthropic-subscription", true))
	stub.active = "claude"
	stub.mu.Unlock()
	wp := resourceWizard(t, client)
	pressRows(t, wp, "resource_next")
	if wp.state.Step != wizard.StepPreference {
		t.Fatalf("missing preference screen: %s %s", wp.state.Step, wp.status)
	}
	rows := wp.rows()
	if len(rows) != 3 {
		t.Fatalf("want the three discovered configurations, got %+v", rows)
	}
	wantKeys := map[string]bool{"frontier": true, "balanced": true, "local": true}
	for _, r := range rows {
		if !wantKeys[r.Key] {
			t.Fatalf("unexpected configuration row %+v", r)
		}
	}
	if rows[0].Key != "frontier" || !strings.Contains(rows[0].Annotation, "(recommended)") {
		t.Fatalf("recommended configuration not annotated first: %+v", rows[0])
	}
}

func TestWizardCompactReviewKeepsDiagnosticsInDetails(t *testing.T) {
	wp := newTestWizardPage(t)
	wp.state.Step = wizard.StepDone
	// FlowVersion 1 keeps the legacy compact-confirmation path: short overview
	// by default, full diagnostics only behind View details.
	wp.state.FlowVersion = 1
	wp.state.UseLocal = true
	text := wp.stepDesc()
	if strings.Contains(text, "locus:") || strings.Contains(text, "Context:") || strings.Contains(text, "Assignments remain editable") {
		t.Fatalf("technical wall remains: %s", text)
	}
	if !strings.Contains(text, "No cloud") {
		t.Fatalf("missing privacy boundary: %s", text)
	}
	found := false
	for i, row := range wp.rows() {
		if row.Key == "details" {
			wp.cursor = i
			wp.selectRow()
			found = true
			break
		}
	}
	if !found {
		t.Fatal("missing details control")
	}
	if !strings.Contains(wp.stepDesc(), "Context:") {
		t.Fatal("details lost full disclosure")
	}
}

func TestWizardTierBulletsAreIndented(t *testing.T) {
	// The retired template screen is gone; open-tier purposes render with a
	// two-space indent on the open models screen.
	wp := newTestWizardPage(t)
	wp.state.UseLocal = true
	wp.state.Step = wizard.StepOpen
	if !strings.Contains(ansi.Strip(wp.View()), "  most-capable") {
		t.Fatalf("tier purpose is not indented: %s", ansi.Strip(wp.View()))
	}
}

func TestWizardCompactReviewDeduplicatesLocalArtifactAliases(t *testing.T) {
	wp := newTestWizardPage(t)
	wp.state.Step = wizard.StepDone
	wp.state.UseLocal = true
	wp.catalogOK = true
	wp.catalog.Models = []agentclient.RuntimeModel{{ID: "one-model", DisplayName: "One Model", DownloadState: "missing"}}
	wp.state.TierPicks = map[string]string{"llama_server.most_capable": "one-model", "llama_server.everyday": "One Model"}
	text := wp.compactSummary()
	if strings.Count(text, "One Model") != 1 || !strings.Contains(text, "1 model download(s)") {
		t.Fatalf("artifact repeated: %s", text)
	}
	if !strings.Contains(text, "Deep reasoning, Everyday development") {
		t.Fatalf("assignments not grouped: %s", text)
	}
}

func TestWizardCompactReviewReflectsClearedCloudOverride(t *testing.T) {
	_, client := newScenario(t)
	wp := scenarioWizard(t, client)
	pressRows(t, wp, "resource_next")
	pressRows(t, wp, "frontier")
	wp.state.TierPicks = map[string]string{"everyday.cloud": ""}
	wp.state.CloudPicksEdited = map[string]bool{"everyday.cloud": true}
	text := wp.compactSummary()
	if !strings.Contains(text, "Everyday development: automatic account default") || strings.Contains(text, "claude-sonnet-4") {
		t.Fatalf("stale cloud model in confirmation: %s", text)
	}
}

func TestWizardDetailsAndModelCustomizationDoNotApply(t *testing.T) {
	stub, client := newScenario(t)
	wp := scenarioWizard(t, client)
	pressRows(t, wp, "resource_next")
	pressRows(t, wp, "local")
	pressRows(t, wp, "details")
	if !wp.showDetails {
		t.Fatal("details not opened")
	}
	pressRows(t, wp, "details")
	pressRows(t, wp, "edit_models")
	if wp.state.Step != wizard.StepOpen || stub.writeCount() != 0 {
		t.Fatal("review navigation applied configuration")
	}
}

func TestWizardSetupHeadingIsBold(t *testing.T) {
	wp := newTestWizardPage(t)
	header := strings.Split(wp.View(), "\n")[0]
	if !strings.Contains(header, "\x1b[1;") && !strings.Contains(header, "\x1b[1m") {
		t.Fatalf("heading lacks bold style: %q", header)
	}
}
