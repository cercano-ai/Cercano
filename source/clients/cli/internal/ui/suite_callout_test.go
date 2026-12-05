package ui

import (
	"strings"
	"testing"

	"github.com/charmbracelet/x/ansi"
)

// suiteReportFixture mirrors the report text the host builds for a failed
// terminal suite task (task_subscription.go): a bold landing/suite headline,
// a per-package failure line, a link to the test log, and the host log path.
const suiteReportFixture = "**Change landed on main; Full suite failed.**\n\n" +
	"Cercano (ec20e8602): TestIntentionalQuitCancelsCompaction (2.06s)\n\n" +
	"[View test log](<file:///tmp/x.log>)\n\n" +
	"Host log: /tmp/x.log"

// TestSuiteReportCalloutRendersOnRedRail verifies a tagged suite-report entry
// routes to the shared callout frame: rail-prefixed rows with the
// "⚠ Test suite failed" label, the body inside, and a closing bare rail —
// and that a plain assistant entry of the same content renders differently.
func TestSuiteReportCalloutRendersOnRedRail(t *testing.T) {
	c := newTestChatView(80, 10)
	e := &Entry{Role: RoleAssistant, Content: suiteReportFixture, suiteReport: true}
	rendered := c.renderEntry(e, 0)
	plain := stripAnsiCSI(rendered)
	if !strings.Contains(plain, "⚠ Test suite failed") {
		t.Fatalf("rendered missing suite label:\n%s", plain)
	}

	rail := c.styles.Error.Render("│")
	rows := strings.Split(rendered, "\n")
	var bareRail bool
	var sawLabelRow bool
	for _, row := range rows {
		stripped := ansi.Strip(row)
		switch {
		case strings.TrimSpace(stripped) == "":
			// empty margin row — allowed
		case strings.Contains(row, rail):
			// rail-prefixed row (label/body/closing rail)
			if strings.Contains(stripped, "⚠ Test suite failed") {
				sawLabelRow = true
			}
			if strings.TrimSpace(strings.TrimPrefix(strings.TrimSpace(stripped), "│")) == "" {
				bareRail = true
			}
		default:
			t.Fatalf("row is neither empty nor rail-prefixed: %q", stripped)
		}
	}
	if !sawLabelRow {
		t.Fatalf("label not on a rail-prefixed row:\n%s", plain)
	}
	if !bareRail {
		t.Fatalf("missing closing bare rail row:\n%s", plain)
	}
	for _, want := range []string{"Change landed on main; Full suite failed.", "TestIntentionalQuitCancelsCompaction", "View test log", "Host log: /tmp/x.log"} {
		if !strings.Contains(plain, want) {
			t.Fatalf("rendered missing body text %q:\n%s", want, plain)
		}
	}

	// The rail must be Error-styled, not Accent-styled.
	accentRail := c.styles.Accent.Render("│")
	if rail == accentRail {
		t.Fatalf("accent and error styles render identically; rail styling not verifiable")
	}
	if !strings.Contains(rendered, rail) || strings.Contains(rendered, accentRail) {
		t.Fatalf("callout rail not rendered with the Error style:\n%s", rendered)
	}

	// A plain assistant entry with the same content must render differently.
	plainEntry := &Entry{Role: RoleAssistant, Content: suiteReportFixture}
	if plainRender := c.renderEntry(plainEntry, 0); plainRender == rendered {
		t.Fatalf("suite-report entry rendered identically to a plain assistant entry:\n%s", rendered)
	}
}

// TestErrorCalloutOutputUnchangedBySharedHelper pins the exact rows the error
// callout produced before the renderCallout refactor: the shared helper must
// be byte-identical to the old skeleton.
func TestErrorCalloutOutputUnchangedBySharedHelper(t *testing.T) {
	c := newTestChatView(80, 10)
	e := newErrorEntry("stream error: rpc closed")
	got := c.renderErrorCallout(strings.Repeat(" ", entryIndent), e)

	rail := c.styles.Error.Render("│")
	prefix := strings.Repeat(" ", entryIndent) + rail + " "
	width := max(2, 80-ansi.StringWidth(prefix))
	want := []string{
		prefix + c.styles.Error.Bold(true).Render("⚠ Stream error"),
	}
	for _, line := range strings.Split(ansi.Wrap("stream error: rpc closed", width, ""), "\n") {
		want = append(want, prefix+c.styles.Muted.Render(line))
	}
	want = append(want, strings.Repeat(" ", entryIndent)+rail)

	if got != strings.Join(want, "\n") {
		t.Fatalf("renderErrorCallout output changed:\ngot:  %q\nwant: %q", got, strings.Join(want, "\n"))
	}
}
