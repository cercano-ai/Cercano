// Package wizard implements the setup wizard's state machine: step
// sequencing, collected answers, and resume persistence. Rendering lives
// in the ui package; nothing here knows about Bubble Tea.
// Design: docs/features/setup-wizard/README.md.
//
// Fresh setup discovers resources, asks for a viable preference, then previews
// confirmation. Shared legacy step values remain readable for migration and
// the shared account/model editing screens.
package wizard

import (
	"fmt"

	"cercano/source/server/pkg/setupstate"
)

// Persisted types live in setupstate; navigation remains in this package.
type Step = setupstate.Step

// State is the persisted wizard state; navigation methods live here.
type State setupstate.State
type Baseline = setupstate.Baseline
type ProfileSnapshot = setupstate.ProfileSnapshot

const (
	StepResources  = setupstate.StepResources
	StepPreference = setupstate.StepPreference
	StepCloud      = setupstate.StepCloud
	StepOpen       = setupstate.StepOpen
	StepDone       = setupstate.StepDone
)

// Sides of the taxonomy, mirroring config.Provider values. Used as TierPicks
// key suffixes.
const (
	SideCloud = "cloud"
	SideOpen  = "open"
)

// New returns a fresh resource-discovery run.
func New() State { return State(setupstate.Fresh()) }

// next returns the step after s. The two middle steps chain to Done; whether
// a run visits them is decided by the UI from the collected configuration (a
// cloud account for the cloud step, open models for the open step), not by
// the state machine.
func (s State) next() Step {
	switch s.Step {
	case StepResources:
		return StepPreference
	case StepPreference, StepCloud:
		return StepDone
	case StepOpen:
		return StepDone
	}
	return StepDone
}

// Prev returns the step before s (for back-navigation), branching the same
// way next does. Everything after the preference step walks back to it, so
// resources and the configuration can be re-reviewed before re-advancing.
// The first step returns itself.
func (s State) Prev() Step {
	switch s.Step {
	case StepResources:
		return StepResources
	case StepPreference:
		return StepResources
	case StepCloud, StepOpen, StepDone:
		return StepPreference
	}
	return StepResources
}

// Advance validates that the current step's answer is present, then moves
// to the next step. The caller persists via Save.
func (s *State) Advance() error {
	switch s.Step {
	case StepResources:
		// Resource discovery is automatic; nothing to validate.
	case StepPreference:
		if s.Preference == "" {
			return fmt.Errorf("choose an available setup preference")
		}
	case StepCloud:
		if s.CloudProvider == "" {
			return fmt.Errorf("cloud step: no provider selected")
		}
		if s.AuthMethod == "" {
			return fmt.Errorf("cloud step: no auth method selected")
		}
	case StepOpen:
		// The open-model set is pre-filled from the curated catalog and
		// editable; sparse picks are legitimate, so nothing to validate here.
	case StepDone:
		return fmt.Errorf("wizard already complete")
	}
	s.Step = s.next()
	return nil
}

// Complete reports whether the run reached the terminal step.
func (s State) Complete() bool { return s.Step == StepDone }

func StatePath() string   { return setupstate.StatePath() }
func Load() (State, bool) { s, ok := setupstate.Load(); return State(s), ok }
func Save(s State) error  { return setupstate.Save(setupstate.State(s)) }
func Clear() error        { return setupstate.Clear() }
