package form

import (
	"strings"
	"testing"
)

// hasBold reports whether a rendered line carries the bold SGR attribute,
// either standalone ("ESC[1m") or as the leading attribute of a compound
// sequence ("ESC[1;38;2;…m").
func hasBold(line string) bool {
	return strings.Contains(line, "\x1b[1m") || strings.Contains(line, "\x1b[1;")
}

func firstLineContaining(view, needle string) string {
	for _, line := range strings.Split(view, "\n") {
		if strings.Contains(line, needle) {
			return line
		}
	}
	return ""
}

// Top-level Config section titles (Routing's "Model tiers", "Task routing",
// "Configured models", and every other tab's sections) must render bold while
// keeping their accent color. Inner group headings stay muted but bold,
// and field labels are untouched.
func TestFormSectionAndGroupTitlesAreBold(t *testing.T) {
	p, s := testStyles()
	f := New([]Section{
		{Title: "Model tiers", Fields: []Field{NewRow("economy", "Economy", "model-economy", true)}},
		{Title: "Task routing", Groups: []Group{
			{Title: "Tier mapping", Fields: []Field{NewReadOnly("chat", "Chat", "economy", "")}},
		}},
	})
	view := f.View(90, p, s)

	title := firstLineContaining(view, "Model tiers")
	if title == "" {
		t.Fatalf("section title missing from view:\n%s", view)
	}
	if !hasBold(title) {
		t.Errorf("top-level section title is not bold: %q", title)
	}
	// Cracker accent is #BDF000 = rgb(189,240,0); the title must keep it.
	if !strings.Contains(title, "38;2;189;240;0") {
		t.Errorf("section title lost its accent color: %q", title)
	}

	group := firstLineContaining(view, "Tier mapping")
	if group == "" {
		t.Fatalf("group title missing from view:\n%s", view)
	}
	if !hasBold(group) {
		t.Errorf("inner group title must be bold: %q", group)
	}
	if row := firstLineContaining(view, "Chat"); row == "" || hasBold(row) {
		t.Errorf("regular field row missing or bold: %q", row)
	}
	if !strings.Contains(group, "\x1b[") {
		t.Errorf("inner group title should remain styled (muted), got plain: %q", group)
	}
}

// The focused collapsible section header (▶ …) switches to the Bright color
// for focus but must also render bold, so titles never lose weight on focus.
func TestFormFocusedSectionHeaderTitleStaysBold(t *testing.T) {
	p, s := testStyles()
	f := New([]Section{{
		Title:  "Configured models",
		Header: NewButton("models", "▸ Configured models", true),
		Fields: []Field{NewReadOnly("m", "Model", "x", "")},
	}})
	f.SetCursor(0)
	view := f.View(90, p, s)
	title := firstLineContaining(view, "Configured models")
	if title == "" || !strings.Contains(title, "▶") {
		t.Fatalf("focused section header title missing from view:\n%s", view)
	}
	if !hasBold(title) {
		t.Errorf("focused section title is not bold: %q", title)
	}
}
