package ui

import (
	"reflect"
	"testing"

	tea "charm.land/bubbletea/v2"

	"cercano/source/clients/cli/internal/wizard"
	"cercano/source/server/pkg/agentclient"
)

// allowedWizardPatchFields is the closed set of ConfigUpdate fields the
// wizard's apply path may touch. Everything else — user-set cloud defaults,
// context-size overrides, retention, watchdog, runtime switches — must ride
// through the wizard untouched. This test pins that: if a new ConfigUpdate
// field starts being set here, it fails until the set is consciously widened.
var allowedWizardPatchFields = map[string]bool{
	"OpenRuntime":    true,
	"ModelTierKey":   true,
	"ModelTierValue": true,
}

func assertPatchTouchesOnlyAllowedFields(t *testing.T, p agentclient.ConfigUpdate) {
	t.Helper()
	v := reflect.ValueOf(p)
	for i := 0; i < v.NumField(); i++ {
		name := v.Type().Field(i).Name
		if !allowedWizardPatchFields[name] && !v.Field(i).IsZero() {
			t.Errorf("patch touches non-allowed field %s=%v", name, v.Field(i))
		}
	}
}

// TestWizardApplyPatchesPreservesExistingUserConfig is the Phase 1
// characterization: the wizard's apply path must carry existing users'
// configuration forward unchanged. Every sparse patch it emits sets only
// the open runtime switch and tier taxonomy slots — never user-chosen
// models, context sizes, retention, or watchdog settings.
func TestWizardApplyPatchesPreservesExistingUserConfig(t *testing.T) {
	cases := []struct {
		name string
		st   wizard.State
	}{
		{
			name: "cloud_only_anthropic",
			st:   wizard.State{CloudProvider: "anthropic"},
		},
		{
			name: "cloud_side_with_open_picks",
			st: wizard.State{
				CloudProvider: "anthropic",
				TierPicks: map[string]string{
					"most_capable.cloud":           "claude-opus-4",
					"llama_server.fast_light_text": "Qwen3 4B Instruct Q4_K_M",
					"llama_server.embedding":       "Bge M3 Q8_0",
				},
			},
		},
		{
			name: "local_only",
			st: wizard.State{
				UseLocal: true,
				TierPicks: map[string]string{
					"llama_server.most_capable": "GLM 4.5 Air Q4_K_M",
					"llama_server.embedding":    "Bge M3 Q8_0",
				},
			},
		},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			for _, p := range wizardApplyPatches(tc.st) {
				assertPatchTouchesOnlyAllowedFields(t, p)
			}
		})
	}
}

// TestWizardApplyPatchesOrderAndShape pins the ordering the finish path
// relies on: the finish patch first (open runtime switch, set only when an
// open-tier pick exists), then one patch per present open-tier pick in
// sorted key order. Cloud keys are excluded here by design — they are
// committed through the profile mutation (applyCloudChoices), never through
// these taxonomy patches; the persisted order in applyConfig is finish
// patch → cloud choices → tier patches.
func TestWizardApplyPatchesOrderAndShape(t *testing.T) {
	st := wizard.State{
		UseLocal: true,
		TierPicks: map[string]string{
			"fast_light.cloud":             "claude-haiku-4",
			"most_capable.cloud":           "claude-opus-4",
			"llama_server.fast_light_text": "Qwen3 4B Instruct Q4_K_M",
			"llama_server.embedding":       "Bge M3 Q8_0",
			"llama_server.most_capable":    "GLM 4.5 Air Q4_K_M",
		},
	}
	patches := wizardApplyPatches(st)
	if len(patches) != 4 { // finish + 3 open picks; cloud keys excluded
		t.Fatalf("want 4 patches (finish + open picks), got %d", len(patches))
	}
	if got := patches[0]; got.OpenRuntime != "llama_server" {
		t.Errorf("first patch: want open-runtime finish (llama_server), got %+v", got)
	}
	assertPatchTouchesOnlyAllowedFields(t, patches[0])
	// Remaining patches: sorted open-slot keys, taxonomy encoding, value
	// carried through verbatim (display-name labels stay display names).
	wantKeys := []string{
		"llama_server.embedding",
		"llama_server.fast_light_text",
		"llama_server.most_capable",
	}
	for i, want := range wantKeys {
		p := patches[i+1]
		if p.ModelTierKey != want {
			t.Errorf("patch %d: want key %s, got %q", i+1, want, p.ModelTierKey)
		}
		if p.ModelTierValue != st.TierPicks[want] {
			t.Errorf("patch %d (%s): value not carried verbatim: %q", i+1, want, p.ModelTierValue)
		}
		assertPatchTouchesOnlyAllowedFields(t, p)
	}
}

// TestWizardApplyWithoutOpenPicksLeavesOpenRuntime pins that a finish with
// no open-tier picks must not flip the open runtime — a user running
// another runtime (or none) keeps it.
func TestWizardApplyWithoutOpenPicksLeavesOpenRuntime(t *testing.T) {
	patches := wizardApplyPatches(wizard.State{CloudProvider: "anthropic"})
	if len(patches) != 1 {
		t.Fatalf("want only the finish patch, got %+v", patches)
	}
	if patches[0].OpenRuntime != "" {
		t.Errorf("finish without open picks must not set OpenRuntime, got %q", patches[0].OpenRuntime)
	}
}

// TestWizardFinishLeavesResumeStateOnFail pins the reversibility seam: a
// failed apply keeps the persisted resume file so re-entry is guided from
// the failed step, not from scratch. (Abandon now only clears state; there
// is no cloud rollback.)
func TestWizardFinishLeavesResumeStateOnFail(t *testing.T) {
	wp := newTestWizardPage(t)
	// Walk to the open step via the UI so the persisted state matches a
	// real user flow: resources → preference (cloud-first) → review, with
	// open-side picks configured.
	enterStepDone(t, wp)
	wp.state.UseLocal = true // open-side picks become editable on the review screen
	pressRows(t, wp, "edit_models")
	if wp.state.Step != wizard.StepOpen {
		t.Fatalf("edit_models should land on the open step, got %s", wp.state.Step)
	}
	// Continue is the last row of the open step.
	for range wp.rows() {
		press(t, wp, tea.KeyDown)
	}
	press(t, wp, tea.KeyEnter)
	if wp.state.Step != wizard.StepDone {
		t.Fatalf("want %s, got %s", wizard.StepDone, wp.state.Step)
	}
	// advance() persisted the state; now fail the apply.
	wp.applyFn = func() error { return errTestFail }
	if _, closed := wp.Update(tea.KeyPressMsg{Code: tea.KeyEnter}); closed {
		t.Fatal("finish with failing apply must not close the page")
	}
	st, ok := wizard.Load()
	if !ok {
		t.Fatal("failed finish must keep the resume state for guided re-entry")
	}
	if st.Step != wizard.StepDone || !st.UseLocal {
		t.Fatalf("resumed state: want open-side@done, got %+v", st)
	}
}

var errTestFail = &testError{"apply failed"}

type testError struct{ msg string }

func (e *testError) Error() string { return e.msg }

// TestWizardApplyIgnoresKeysOutsideOpenTierSet pins that keys the open-tier
// taxonomy does not own — legacy cloud slots, other runtimes, retired
// keys — are never applied, no matter what the resume state carries.
func TestWizardApplyIgnoresKeysOutsideOpenTierSet(t *testing.T) {
	patches := wizardApplyPatches(wizard.State{TierPicks: map[string]string{
		"llama_server.everyday": "wanted", "ollama.everyday": "unrelated", "retired.local": "stale", "everyday.cloud": "cloud",
	}})
	if len(patches) != 2 || patches[1].ModelTierKey != "llama_server.everyday" {
		t.Fatalf("unowned keys applied: %+v", patches)
	}
}
