package ui

import (
	"fmt"
	"strings"
	"testing"

	"cercano/source/clients/cli/internal/form"
)

func TestGoogleSettingsNarrowAction(t *testing.T) {
	for _, width := range []int{30, 36, 40} {
		t.Run(fmt.Sprint(width), func(t *testing.T) {
			sp := sampleSettingsPage(width, 80)
			sections := sp.form.Sections
			if len(sections) < 3 || sections[0].Title != "Permissions" || sections[1].Title != "Server" || sections[2].Title != "Google Workspace" {
				t.Fatal("Google must follow the existing Permissions and Server sections")
			}
			foundAction := false
			for _, field := range sections[2].Fields {
				if field.Key() == "google-tools" && field.Display() != "see Google account" {
					t.Fatalf("settings must refer to live account status, not assert disabled: %q", field.Display())
				}
				if field.Key() == "google-account" {
					foundAction = true
				}
			}
			if !foundAction {
				t.Fatal("Google account action missing")
			}
			googleForm := form.New([]form.Section{sections[2]})
			out := layoutStrip(strings.Join(googleForm.Lines(width, sp.palette, sp.styles), "\n"))
			if !strings.Contains(out, "[ Google account ]") {
				t.Fatalf("Google action must fit intact at width %d:\n%s", width, out)
			}
			for _, line := range strings.Split(out, "\n") {
				runes := []rune(line)
				if len(runes) >= 3 && runes[0] == '│' && runes[1] == ' ' && runes[2] != ' ' && runes[2] != '─' && runes[2] != '╰' && runes[2] != '╯' {
					t.Fatalf("content wrapped flush-left: %q", line)
				}
			}
		})
	}
}
