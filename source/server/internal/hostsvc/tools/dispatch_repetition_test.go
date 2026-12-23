package tools

import (
	"errors"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

// A sub-agent that falls into a repetition loop is stopped inside its first
// reply. The parent must receive the same handoff as any other typed terminal
// failure: the partial-work notice and the transcript pointer, a distinct
// failure class in the log, the serving provider's name, and none of the
// repeated text. One request only: a "continue" request re-sends the loop.
func TestRunAgenticDispatch_RepetitionLoop_PropagatesHandoff(t *testing.T) {
	svc := New(nil, nil, nil, nil)
	logPath := installTestFailureLog(t, svc)
	svc.SetRegistry(regWith(permStub{"Read", agenttools.PermR}))

	const sentence = "Let me check which process handles the request. I need to find the function that runs the worker. "
	loop := []llm.StreamEvent{{Type: llm.EventMessageStart}}
	for range 194 {
		loop = append(loop, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: sentence})
	}
	loop = append(loop, llm.StreamEvent{Type: llm.EventMessageStop, StopReason: llm.StopReasonLength})
	p := &turnsProvider{name: "looping", turns: [][]llm.StreamEvent{loop, loop}}

	var res dispatch.Result
	var err error
	_ = captureStdoutLog(t, func() {
		res, err = svc.RunAgenticDispatch(t.Context(), dispatch.Spec{Mode: dispatch.Agentic, Task: "trace the worker", Tools: []string{"Read"}, MaxIterations: 4, ConversationID: "parent"}, inference.Selection{Provider: p}, "fixture")
	})
	if p.calls != 1 {
		t.Fatalf("provider requests = %d, want 1 (no continuation of a repetition loop)", p.calls)
	}
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != llm.ErrOutputRepetition {
		t.Fatalf("want typed output_repetition, got %v", err)
	}
	if le.Provider != "looping" {
		t.Errorf("error provider = %q, want the serving provider name", le.Provider)
	}
	if !strings.Contains(res.Text, "NOT completed") || !strings.Contains(res.Text, "transcript") {
		t.Errorf("parent must get the partial-work handoff and transcript pointer, got %q", res.Text)
	}
	if strings.Contains(res.Text, "which process") || strings.Contains(err.Error(), "which process") {
		t.Errorf("repeated text must not reach the parent: text=%q err=%q", res.Text, err)
	}
	if res.Suspicious {
		t.Error("a typed repetition failure is not a suspicious no-op")
	}
	if logData := readFailureLog(t, logPath); !strings.Contains(logData, `"error_class":"output_repetition"`) {
		t.Errorf("failure log must classify the repetition distinctly, got: %s", logData)
	}
}
