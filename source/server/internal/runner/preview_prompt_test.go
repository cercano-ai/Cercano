package runner

import (
	"strings"
	"testing"

	"cercano/source/server/internal/agent"
)

// The system prompt must describe Cercano as available in both the desktop app
// and the terminal, and carry the shared preview/link guidance: local previews
// open in the integrated browser, web links open in the external browser.
func TestBuildSystemPrompt_DesktopPreviewGuidance(t *testing.T) {
	prompt := BuildSystemPrompt(Deps{}, "", agent.Profile{})

	if strings.Contains(prompt, "operating in a terminal") {
		t.Fatalf("prompt must not describe Cercano as terminal-only; got:\n%s", prompt)
	}
	for _, want := range []string{
		"desktop app and terminal",
		"integrated browser",
		"[Open mockup](scratch/index.html)",
		"[Documentation](https://example.com/)",
		"external browser",
	} {
		if !strings.Contains(prompt, want) {
			t.Errorf("prompt should contain %q", want)
		}
	}
}
