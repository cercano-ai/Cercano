package ui

import (
	"strings"
	"testing"
)

// TestRetryWarningRoutesToWarningCallout is the focused rendering regression
// for the provider retry warning ("⚠ openai-responses server busy — trying
// once more"): the live chatProgressMsg path must tag the entry for the
// warning callout (Warn rail, warning label), not the red error callout.
func TestRetryWarningRoutesToWarningCallout(t *testing.T) {
	cv := newTestChatView(80, 10)
	cv.Apply(chatProgressMsg{note: normalizeProgress("⚠ openai-responses server busy — trying once more")})
	entries := cv.Entries()
	if len(entries) == 0 {
		t.Fatal("no entries after chatProgressMsg")
	}
	last := entries[len(entries)-1]
	if !last.isWarningCallout() {
		t.Fatalf("retry warning not tagged as warning callout: %+v", last)
	}
	if last.isErrorCallout() {
		t.Fatalf("retry warning must not be tagged as error callout: %+v", last)
	}
	if last.Content != "openai-responses server busy — trying once more" {
		t.Fatalf("Content = %q, want %q", last.Content, "openai-responses server busy — trying once more")
	}
}

// TestWarningCalloutRendersWarnRail verifies the shared callout frame renders
// the retry warning with the theme's Warn (yellow) style and a warning label,
// and that the body keeps the raw text without repeating the ⚠ glyph.
func TestWarningCalloutRendersWarnRail(t *testing.T) {
	c := newTestChatView(80, 10)
	e := newWarningEntry("⚠ \x1b[2mopenai-responses\x1b[0m server busy — trying once more")
	rendered := c.renderEntry(e, 0)
	plain := stripAnsiCSI(rendered)
	if !strings.Contains(plain, "⚠ Provider retrying") {
		t.Fatalf("rendered missing warning label:\n%s", plain)
	}
	if !strings.Contains(plain, "openai-responses server busy — trying once more") {
		t.Fatalf("rendered missing sanitized body:\n%s", plain)
	}
	if !strings.Contains(plain, "│") {
		t.Fatalf("rendered missing callout rail:\n%s", plain)
	}
	// The rail is styled with Warn, not Error: the styled rail glyph must
	// differ from the error-styled "│" used by the error callout.
	warnRail := c.styles.Warn.Render("│")
	errRail := c.styles.Error.Render("│")
	if warnRail == errRail {
		t.Fatalf("warn and error styles render identically; rail styling not verifiable")
	}
	if !strings.Contains(rendered, warnRail) {
		t.Fatalf("callout rail not rendered with the Warn style:\n%s", rendered)
	}
	// The bold label carries the ⚠ glyph, and the body must not repeat it.
	if strings.Count(plain, "⚠") != 1 {
		t.Fatalf("glyph should appear exactly once:\n%s", plain)
	}
}

// TestNewWarningEntrySanitizesAndTags checks the constructor: sanitizes, drops
// a leading "⚠ " (the label supplies the glyph), and tags for the warning
// callout — not the error callout.
func TestNewWarningEntrySanitizesAndTags(t *testing.T) {
	e := newWarningEntry("⚠ \x1b[1mretrying\x07 connection")
	if e.Role != RoleSystem || !e.warningCallout {
		t.Fatalf("entry not tagged for the warning callout: %+v", e)
	}
	if e.errorCallout {
		t.Fatalf("warning entry must not be tagged as error callout: %+v", e)
	}
	if e.Content != "retrying connection" {
		t.Fatalf("Content = %q, want %q", e.Content, "retrying connection")
	}
}

// TestUntaggedSystemEntryStillMuted keeps backwards compatibility: an ordinary
// RoleSystem entry must not route to the warning callout.
func TestUntaggedSystemEntryStillMuted(t *testing.T) {
	c := newTestChatView(80, 10)
	e := &Entry{Role: RoleSystem, Content: "some plain note"}
	rendered := stripAnsiCSI(c.renderEntry(e, 0))
	if strings.Contains(rendered, "⚠ Warning") {
		t.Fatalf("untagged entry routed to the warning callout:\n%s", rendered)
	}
	if strings.Contains(rendered, "│") {
		t.Fatalf("untagged entry gained a callout rail:\n%s", rendered)
	}
	if !strings.Contains(rendered, "some plain note") {
		t.Fatalf("untagged entry lost its content:\n%s", rendered)
	}
}
