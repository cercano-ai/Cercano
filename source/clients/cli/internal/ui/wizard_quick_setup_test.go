package ui

// The retired quick-setup entry screen (locus template selection) was removed:
// the wizard now runs on the collected configuration alone, starting at the
// resource screen. These tests pin the replacement entry behaviors.

import (
	"cercano/source/clients/cli/internal/wizard"
	"testing"
)

func TestWizardConnectedAccountReachesPreviewBeforeApply(t *testing.T) {
	wp := newTestWizardPage(t)
	applied := false
	wp.applyFn = func() error { applied = true; return nil }
	enterStepDone(t, wp) // providers → frontier preference → review
	if wp.state.Step != wizard.StepDone || wp.state.AuthMethod != "existing" {
		t.Fatalf("expected existing-account preview, got %+v", wp.state)
	}
	if applied {
		t.Fatal("setup applied before confirmation")
	}
}

func TestWizardFreshUserMustConnectBeforePreview(t *testing.T) {
	wp := newTestWizardPage(t)
	pressRows(t, wp, "resource_next")
	if wp.state.Step != wizard.StepPreference {
		t.Fatalf("want configuration screen, got %s: %s", wp.state.Step, wp.status)
	}
	rows := wp.rows()
	if len(rows) != 1 || rows[0].Key != "resources" {
		t.Fatalf("fresh user must only be offered the way back to providers, got %+v", rows)
	}
	pressRows(t, wp, "resources")
	if wp.state.Step != wizard.StepResources {
		t.Fatalf("back row should return to providers, got %s", wp.state.Step)
	}
}

func TestWizardBackFromFirstScreenClosesRun(t *testing.T) {
	// There is no template screen to return to any more: backing out of the
	// first screen closes the run instead.
	wp := newTestWizardPage(t)
	if !wp.back() {
		t.Fatal("back from the first screen should close the run")
	}
}
