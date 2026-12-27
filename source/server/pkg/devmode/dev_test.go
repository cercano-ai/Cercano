package devmode

import (
	"strings"
	"testing"
)

func TestDesktopDevKickoffNamesDesktopDocs(t *testing.T) {
	kick := DesktopDevKickoff("/tmp/x")
	for _, want := range []string{
		"Cercano Avalonia desktop app",
		"/tmp/x",
		"docs/features/desktop/design.md",
		"docs/agent/README.md",
		"docs/agent/self-dev.md",
	} {
		if !strings.Contains(kick, want) {
			t.Fatalf("desktop kickoff missing %q", want)
		}
	}
	for _, banned := range []string{"docs/features/cli/README.md", "CLI track"} {
		if strings.Contains(kick, banned) {
			t.Fatalf("desktop kickoff still names %q", banned)
		}
	}
}

func TestCLIDevKickoffUnchanged(t *testing.T) {
	if !strings.Contains(DevKickoff("/tmp/x"), "docs/features/cli/README.md") {
		t.Fatal("CLI kickoff no longer names the CLI README")
	}
}
