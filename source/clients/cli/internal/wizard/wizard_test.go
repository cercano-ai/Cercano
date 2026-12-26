package wizard

import (
	"os"
	"path/filepath"
	"testing"
)

func useTempState(t *testing.T) string {
	t.Helper()
	path := filepath.Join(t.TempDir(), "wizard_state.yaml")
	t.Setenv("CERCANO_WIZARD_STATE", path)
	return path
}

// runToEnd drives the machine to completion, filling answers as the UI would,
// and returns the visited step sequence.
func runToEnd(t *testing.T, s State) []Step {
	t.Helper()
	steps := []Step{s.Step}
	for !s.Complete() {
		switch s.Step {
		case StepPreference:
			s.Preference = "balanced"
		case StepCloud:
			s.CloudProvider, s.AuthMethod = "anthropic", "meridian"
		}
		if err := s.Advance(); err != nil {
			t.Fatalf("advance from %s: %v", steps[len(steps)-1], err)
		}
		steps = append(steps, s.Step)
	}
	return steps
}

func eqSteps(a, b []Step) bool {
	if len(a) != len(b) {
		return false
	}
	for i := range a {
		if a[i] != b[i] {
			return false
		}
	}
	return true
}

// The state machine chains Resources → Preference → Done. Whether a run also
// visits the cloud/open middle steps is decided by the UI from the collected
// configuration, not by the machine, so the base sequence never includes them.
func TestFreshRunChainsThroughPreference(t *testing.T) {
	got := runToEnd(t, New())
	want := []Step{StepResources, StepPreference, StepDone}
	if !eqSteps(got, want) {
		t.Fatalf("fresh run: want %v, got %v", want, got)
	}
}

// Resuming at a middle step (the UI can leave the user on one) still advances
// to Done directly.
func TestMiddleStepAdvancesToDone(t *testing.T) {
	cloud := State{Step: StepCloud, CloudProvider: "anthropic", AuthMethod: "meridian"}
	if got, want := runToEnd(t, cloud), []Step{StepCloud, StepDone}; !eqSteps(got, want) {
		t.Fatalf("cloud: want %v, got %v", want, got)
	}
	open := State{Step: StepOpen}
	if got, want := runToEnd(t, open), []Step{StepOpen, StepDone}; !eqSteps(got, want) {
		t.Fatalf("open: want %v, got %v", want, got)
	}
}

func TestPrevWalksBackToPreference(t *testing.T) {
	for _, from := range []Step{StepCloud, StepOpen, StepDone} {
		s := State{Step: from}
		if got := s.Prev(); got != StepPreference {
			t.Errorf("%s.Prev = %s, want %s", from, got, StepPreference)
		}
	}
	if got := (State{Step: StepPreference}).Prev(); got != StepResources {
		t.Errorf("preference.Prev = %s, want %s", got, StepResources)
	}
	if got := (State{Step: StepResources}).Prev(); got != StepResources {
		t.Errorf("resources.Prev = %s, want %s", got, StepResources)
	}
}

func TestAdvanceRejectsMissingAnswers(t *testing.T) {
	s := State{Step: StepPreference}
	if err := s.Advance(); err == nil {
		t.Error("preference without answer: want error")
	}
	s.Preference = "balanced"
	if err := s.Advance(); err != nil {
		t.Fatalf("advance: %v", err)
	}
	if s.Step != StepDone {
		t.Fatalf("after preference: want %s, got %s", StepDone, s.Step)
	}
	cloud := State{Step: StepCloud}
	if err := cloud.Advance(); err == nil {
		t.Error("cloud without provider/auth: want error")
	}
	cloud.CloudProvider = "openai"
	if err := cloud.Advance(); err == nil {
		t.Error("cloud without auth method: want error")
	}
	cloud.AuthMethod = "api_key"
	if err := cloud.Advance(); err != nil {
		t.Fatalf("cloud advance: %v", err)
	}
	done := State{Step: StepDone}
	if err := done.Advance(); err == nil {
		t.Error("advancing past done: want error")
	}
}

func TestResumeRoundTrip(t *testing.T) {
	useTempState(t)
	if _, ok := Load(); ok {
		t.Fatal("empty dir: want nothing to resume")
	}
	s := State{Step: StepCloud, CloudProvider: "anthropic", AuthMethod: "meridian"}
	s.TierPicks = map[string]string{"everyday.cloud": "custom"}
	s.CloudPicksEdited = map[string]bool{"everyday.cloud": true}
	if err := Save(s); err != nil {
		t.Fatalf("save: %v", err)
	}
	got, ok := Load()
	if !ok {
		t.Fatal("want resumable state")
	}
	if !got.CloudPicksEdited["everyday.cloud"] || got.TierPicks["everyday.cloud"] != "custom" {
		t.Fatal("explicit cloud choice marker lost on resume")
	}
	if got.Step != StepCloud {
		t.Errorf("resume: want step=%s, got step=%s", StepCloud, got.Step)
	}
}

func TestDoneStepStillResumes(t *testing.T) {
	// Reaching the summary screen is not completion — only a successful
	// apply clears the file. Quitting there must resume to the summary.
	useTempState(t)
	if err := Save(State{Step: StepDone}); err != nil {
		t.Fatalf("save: %v", err)
	}
	got, ok := Load()
	if !ok {
		t.Fatal("done-step state: want resume")
	}
	if got.Step != StepDone {
		t.Errorf("resume: want %s, got %s", StepDone, got.Step)
	}
}

func TestBaselineRoundTrip(t *testing.T) {
	// The baseline must survive persistence so a resumed (or crashed) run
	// can still be abandoned back to the pre-wizard configuration.
	useTempState(t)
	s := State{Step: StepResources}
	s.Baseline = &Baseline{
		ActiveProfile: "default",
		Profiles: []ProfileSnapshot{
			{Name: "default", Flavor: "messages", BaseURL: "http://127.0.0.1:3456", Model: "claude-fable-5", Route: "meridian"},
		},
	}
	if err := Save(s); err != nil {
		t.Fatalf("save: %v", err)
	}
	got, ok := Load()
	if !ok {
		t.Fatal("want resumable state")
	}
	if got.Baseline == nil {
		t.Fatal("resume: baseline lost")
	}
	if got.Baseline.ActiveProfile != "default" || len(got.Baseline.Profiles) != 1 {
		t.Fatalf("resume: baseline %+v", got.Baseline)
	}
	if p := got.Baseline.Profiles[0]; p.Route != "meridian" || p.BaseURL != "http://127.0.0.1:3456" {
		t.Errorf("resume: profile snapshot %+v", p)
	}
}

func TestClear(t *testing.T) {
	path := useTempState(t)
	if err := Clear(); err != nil {
		t.Fatalf("clear with no file: %v", err)
	}
	if err := Save(New()); err != nil {
		t.Fatalf("save: %v", err)
	}
	if err := Clear(); err != nil {
		t.Fatalf("clear: %v", err)
	}
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Error("clear: state file still present")
	}
}

func TestResourceFirstNavigationAndResume(t *testing.T) {
	useTempState(t)
	s := New()
	if s.Step != StepResources || s.FlowVersion != 2 {
		t.Fatalf("wrong fresh state: %+v", s)
	}
	if err := s.Advance(); err != nil || s.Step != StepPreference {
		t.Fatalf("resources: %+v %v", s, err)
	}
	if err := s.Advance(); err == nil {
		t.Fatal("missing preference accepted")
	}
	s.Preference = "local"
	s.UseLocal = true
	if err := s.Advance(); err != nil || s.Step != StepDone {
		t.Fatalf("preference: %+v %v", s, err)
	}
	if s.Prev() != StepPreference {
		t.Fatal("review back must return to preference")
	}
	if err := Save(s); err != nil {
		t.Fatal(err)
	}
	loaded, ok := Load()
	if !ok || loaded.Preference != "local" || !loaded.UseLocal {
		t.Fatal("resource preference lost on resume")
	}
}
