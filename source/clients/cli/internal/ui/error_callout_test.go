package ui

import (
	"errors"
	"strings"
	"testing"
)

// TestErrorEntryTextStripsANSIAndControl verifies errorEntryText mirrors
// inputRequestText: ANSI escapes and control characters (except \n and \t)
// are stripped so raw payloads can't corrupt the transcript.
func TestErrorEntryTextStripsANSIAndControl(t *testing.T) {
	got := errorEntryText("\x1b[31mboom\x1b[0m\aok\nline\ttab\x00tail")
	if got != "boomok\nline\ttabtail" {
		t.Fatalf("errorEntryText = %q, want %q", got, "boomok\nline\ttabtail")
	}
}

// TestErrorCalloutLabelClasses checks each known producer prefix maps to its
// dedicated bold label, and unknown text falls back to the generic label.
func TestErrorCalloutLabelClasses(t *testing.T) {
	cases := []struct{ body, want string }{
		{"stream error: rpc closed", "⚠ Stream error"},
		{"tool error: exit 1", "⚠ Tool error"},
		{"error: agent unavailable", "⚠ Agent unavailable"},
		{"error: dial tcp refused", "⚠ Error"},
		{"export failed: no path", "⚠ Export failed"},
		{"resume failed: agent unavailable", "⚠ Resume failed"},
		{"permission decision failed: timeout", "⚠ Permission decision failed"},
		{"context-regen failed: offline", "⚠ Context-regen failed"},
		{"elide-context failed: busy", "⚠ Elide-context failed"},
		{"model scan failed: 404", "⚠ Model scan failed"},
		{"sub-agent failed: boom", "⚠ Sub-agent failed"},
		{"failed to reopen sub-agent tab: gone", "⚠ Error"},
		{"⚠ tool error: exit 1", "⚠ Tool error"},
		{"totally unknown text", "⚠ Error"},
	}
	for _, tc := range cases {
		if got := errorCalloutLabel(tc.body); got != tc.want {
			t.Errorf("errorCalloutLabel(%q) = %q, want %q", tc.body, got, tc.want)
		}
	}
}

// TestErrorCalloutRendersRoutesTaggedEntry verifies the chat view renders a
// tagged error entry on the Error rail with the class label, and that the raw
// body text survives sanitization.
func TestErrorCalloutRendersRoutesTaggedEntry(t *testing.T) {
	c := newTestChatView(80, 10)
	e := newErrorEntry("stream error: \x1b[31mrpc\x1b[0m unavailable")
	rendered := c.renderEntry(e, 0)
	plain := stripAnsiCSI(rendered)
	if !strings.Contains(plain, "⚠ Stream error") {
		t.Fatalf("rendered missing class label:\n%s", plain)
	}
	if !strings.Contains(plain, "rpc unavailable") {
		t.Fatalf("rendered missing sanitized body:\n%s", plain)
	}
	if !strings.Contains(plain, "│") {
		t.Fatalf("rendered missing callout rail:\n%s", plain)
	}
	// The rail is styled with Error, not Accent: the styled rail glyph must
	// differ from the accent-styled "│" used by the input-request callout.
	accent := c.styles.Accent.Render("│")
	errRail := c.styles.Error.Render("│")
	if accent == errRail {
		t.Fatalf("accent and error styles render identically; rail styling not verifiable")
	}
	if !strings.Contains(rendered, errRail) || strings.Contains(rendered, accent) {
		t.Fatalf("callout rail not rendered with the Error style:\n%s", rendered)
	}
	// The bold label carries the ⚠ glyph, and the body must not repeat it.
	if strings.Count(plain, "⚠") != 1 {
		t.Fatalf("glyph should appear exactly once:\n%s", plain)
	}
}

// TestUntaggedSystemEntryStillGray keeps backwards compatibility: an ordinary
// RoleSystem entry must not route to the error callout.
func TestUntaggedSystemEntryStillGray(t *testing.T) {
	c := newTestChatView(80, 10)
	e := &Entry{Role: RoleSystem, Content: "stream error: plain"}
	rendered := stripAnsiCSI(c.renderEntry(e, 0))
	if strings.Contains(rendered, "⚠ Stream error") {
		t.Fatalf("untagged entry routed to the error callout:\n%s", rendered)
	}
	if strings.Contains(rendered, "│") {
		t.Fatalf("untagged entry gained a callout rail:\n%s", rendered)
	}
	if !strings.Contains(rendered, "stream error: plain") {
		t.Fatalf("untagged entry lost its content:\n%s", rendered)
	}
}

// TestNewErrorEntrySanitizesAndTags checks the constructor: sanitizes, drops a
// leading "⚠ " (the label supplies the glyph), and tags for the callout.
func TestNewErrorEntrySanitizesAndTags(t *testing.T) {
	e := newErrorEntry("⚠ \x1b[1mtool error:\x07 exit 2")
	if e.Role != RoleSystem || !e.errorCallout {
		t.Fatalf("entry not tagged for the error callout: %+v", e)
	}
	if e.Content != "tool error: exit 2" {
		t.Fatalf("Content = %q, want %q", e.Content, "tool error: exit 2")
	}
}

// TestStreamErrorRoutesToErrorCallout drives the chatErrorMsg producer end to
// end and asserts the appended entry is tagged for the red callout.
func TestStreamErrorRoutesToErrorCallout(t *testing.T) {
	cv := newTestChatView(80, 10)
	cv.Apply(chatErrorMsg{err: errors.New("rpc died")})
	entries := cv.Entries()
	if len(entries) == 0 {
		t.Fatal("no entries after chatErrorMsg")
	}
	last := entries[len(entries)-1]
	if !last.isErrorCallout() {
		t.Fatalf("stream error entry not tagged as error callout: %+v", last)
	}
	if last.Content != "stream error: rpc died" {
		t.Fatalf("Content = %q, want %q", last.Content, "stream error: rpc died")
	}
}
