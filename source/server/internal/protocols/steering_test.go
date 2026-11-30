package protocols

import (
	"strings"
	"testing"
)

func TestSteeringBlockContainsRulesAndTriggers(t *testing.T) {
	ps := []Protocol{
		{Name: "a", Trigger: "Trigger A here.", Body: "Body A must not be injected."},
		{Name: "b", Trigger: "Trigger B here.", Body: "Body B must not be injected."},
	}
	out := SteeringBlock(ps)
	if !strings.Contains(out, "plain English") {
		t.Fatal("missing plain-English rule")
	}
	protocolSection := out[strings.Index(out, "Workflow protocols"):]
	if strings.Count(protocolSection, "\n- ") != len(ps) {
		t.Fatalf("got %d trigger lines, want %d", strings.Count(protocolSection, "\n- "), len(ps))
	}
	if strings.Count(out, "Trigger A here.") != 1 || strings.Count(out, "Trigger B here.") != 1 {
		t.Fatal("both triggers must appear exactly once")
	}
	if strings.Contains(out, "Body A must not be injected.") || strings.Contains(out, "Body B must not be injected.") {
		t.Fatal("steering block must include trigger lines only, not protocol bodies")
	}
	before := strings.Count(out, "\n")
	out2 := SteeringBlock(append(ps, Protocol{Name: "c", Trigger: "Trigger C here."}))
	if strings.Count(out2, "\n") != before+1 {
		t.Fatal("adding a protocol should add exactly one trigger line")
	}
}

func TestSteeringBlockEmptyProtocols(t *testing.T) {
	out := SteeringBlock(nil)
	if !strings.Contains(out, "plain English") {
		t.Fatal("rules must be present even with no protocols")
	}
}

// The always-on rules must make ASD-STE100 Simplified Technical English the
// default writing style, say when that default yields, and keep it away from
// text that must stay literal.
func TestSteeringBlockDefaultsToSimplifiedTechnicalEnglish(t *testing.T) {
	out := SteeringBlock(nil)
	for _, want := range []string{
		"ASD-STE100 Simplified Technical English",
		"unless the user or the project instructions ask for a different style",
		"one word for one meaning",
		"active voice",
		"one idea in each sentence",
		"25 words or fewer",
		"a reader who has not followed the work",
		"spell out acronyms the first time",
		"not to code, commands, file contents, or quoted text",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("steering block missing %q", want)
		}
	}
}

func TestSteeringBlockContainsCheckpointNudge(t *testing.T) {
	out := SteeringBlock(nil)
	if !strings.Contains(out, "checkpoint") {
		t.Fatal("steering block must contain checkpoint nudge")
	}
}
