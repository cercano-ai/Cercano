package compaction

import (
	"strings"
	"testing"

	"cercano/source/server/internal/llm"
)

func TestBuildSummaryPrompt_FrontloadsSurvivalSections(t *testing.T) {
	// GOAL, STATE and OPEN must come before the detail sections. When the
	// summarizer model hits its output-token cap, whatever it emitted FIRST
	// is what survives; goal/state/open are the sections a fresh session
	// cannot reconstruct from the transcript tail, so they must be written
	// before DECISIONS/PROPOSALS/FINDINGS/FILES detail.
	body := BuildSummaryPrompt([]llm.Message{textMsg(llm.RoleUser, "hi")})
	order := []string{"GOAL:", "STATE:", "OPEN:", "DECISIONS:", "PROPOSALS:", "FINDINGS:", "FILES:"}
	at := -1
	for _, want := range order {
		i := strings.Index(body, want)
		if i < 0 {
			t.Fatalf("prompt missing section header %q", want)
		}
		if i <= at {
			t.Fatalf("prompt section %q out of order (at %d, previous header at %d)", want, i, at)
		}
		at = i
	}
}

func TestBuildSummaryPrompt_TargetsConciseOutput(t *testing.T) {
	// The summary must stay well under the summarizer's output allowance so a
	// model that follows the prompt cannot hit the cap and get cut off
	// mid-section. The prompt must state the concise target explicitly.
	body := BuildSummaryPrompt([]llm.Message{textMsg(llm.RoleUser, "hi")})
	if !strings.Contains(body, "1024") {
		t.Fatal("prompt must state the concise output target (under 1024 tokens)")
	}
}
