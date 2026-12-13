package ui

import (
	"strings"
	"testing"

	"github.com/charmbracelet/x/ansi"

	"cercano/source/server/pkg/agentclient"
)

// footerPlainWidth measures the rendered footer's terminal columns after
// removing ANSI styling, so assertions are about visible geometry, not bytes.
func footerPlainWidth(s string) int {
	return ansi.StringWidth(ansi.Strip(s))
}

// footerFitsModel drives the telemetry a completed turn leaves behind and
// seeds a context reading, permission mode, and a width for fit tests.
func footerFitsModel(t *testing.T, width int) Model {
	t.Helper()
	m := newStreamTestModel()
	m.width = width
	m.modelMaxTokens = 128000
	m.cumIn = 10000
	m.permissionMode = "permissive"
	driveStreamDone(t, &m, 12, 34, "", "qwen3-coder")
	return m
}

// TestFooterKeepsFullContentAtWideWidth pins the "shorten only as needed"
// contract: at a wide width the footer is unchanged — full help text, cloud
// state, context bar with exact counts, and the mode label all survive.
func TestFooterKeepsFullContentAtWideWidth(t *testing.T) {
	m := footerFitsModel(t, 200)
	plain := stripAnsiCSI(m.renderStatus())

	for _, want := range []string{"ctx ", "cloud: ok", "mode: permissive", "/help for cmds", "128.0k"} {
		if !strings.Contains(plain, want) {
			t.Errorf("wide footer should keep %q; got: %q", want, plain)
		}
	}
	if !strings.ContainsAny(plain, "█░") {
		t.Errorf("wide footer should keep the context bar; got: %q", plain)
	}
	if w := footerPlainWidth(m.renderStatus()); w > 200 {
		t.Errorf("wide footer width %d exceeds terminal width 200", w)
	}
}

// TestFooterShortensInsteadOfWrapping is the core contract: at every width the
// footer must occupy exactly one terminal row of at most m.width columns —
// shortening segments per the approved ladder rather than wrapping onto a
// second row (the pre-fix behavior) and, at extreme widths, ellipsising.
func TestFooterShortensInsteadOfWrapping(t *testing.T) {
	for _, width := range []int{200, 120, 80, 60, 40, 30, 24, 20, 16, 12, 8, 4} {
		m := footerFitsModel(t, width)
		raw := m.renderStatus()
		plain := stripAnsiCSI(raw)

		if strings.Contains(raw, "\n") {
			t.Errorf("width %d: footer wrapped onto multiple rows: %q", width, plain)
		}
		if w := footerPlainWidth(raw); w > width {
			t.Errorf("width %d: footer occupies %d columns, exceeds terminal", width, w)
		}
		// Ladder order: "/help for cmds" is shortened to "/help" BEFORE
		// "cloud: ok" is dropped, and cloud is dropped BEFORE the whole help
		// segment goes away. So whenever the full "for cmds" text is visible,
		// the cloud chip must still be there too.
		if strings.Contains(plain, "for cmds") && !strings.Contains(plain, "cloud: ok") {
			t.Errorf("width %d: 'for cmds' survived a narrower ladder rung than cloud: ok: %q", width, plain)
		}
	}
}

// TestFooterNarrowLadderOrder walks the approved shortening ladder at
// hand-picked widths and asserts which content survives at each rung.
func TestFooterNarrowLadderOrder(t *testing.T) {
	// Wide: everything. (Covered in detail by TestFooterKeepsFullContentAtWideWidth.)

	// Narrow-ish: help shortened to "/help", cloud: ok dropped, but the
	// context bar, exact counts, and mode chip are all still present.
	m := footerFitsModel(t, 70)
	plain := stripAnsiCSI(m.renderStatus())
	if strings.Contains(plain, "for cmds") {
		t.Errorf("width 60: help should be shortened to /help; got: %q", plain)
	}
	if strings.Contains(plain, "cloud: ok") {
		t.Errorf("width 60: cloud: ok should be dropped; got: %q", plain)
	}
	if !strings.Contains(plain, "/help") {
		t.Errorf("width 60: /help should survive; got: %q", plain)
	}
	if !strings.Contains(plain, "mode: permissive") {
		t.Errorf("width 60: mode chip should survive; got: %q", plain)
	}
	if !strings.Contains(plain, "/128.0k") {
		t.Errorf("width 60: exact counts should survive this rung; got: %q", plain)
	}

	// Narrower: the bar is gone and exact counts are gone, but the context
	// percentage survives, as does the permission mode.
	m = footerFitsModel(t, 30)
	plain = stripAnsiCSI(m.renderStatus())
	if strings.ContainsAny(plain, "█░") {
		t.Errorf("width 30: context bar should be removed; got: %q", plain)
	}
	if strings.Contains(plain, "/128.0k") {
		t.Errorf("width 30: exact token counts should be removed; got: %q", plain)
	}
	if !strings.Contains(plain, "ctx ") || !strings.Contains(plain, "%") {
		t.Errorf("width 30: ctx percentage should survive; got: %q", plain)
	}
	if !strings.Contains(plain, "permissive") {
		t.Errorf("width 30: permission mode value should survive; got: %q", plain)
	}

	// Extreme: nothing readable is left but an ellipsis marker — never a wrap,
	// never a dangling separator.
	m = footerFitsModel(t, 8)
	raw := m.renderStatus()
	plain = stripAnsiCSI(raw)
	if strings.Contains(raw, "\n") {
		t.Errorf("width 8: footer wrapped: %q", plain)
	}
	if w := footerPlainWidth(raw); w > 8 {
		t.Errorf("width 8: footer occupies %d columns", w)
	}
	if !strings.Contains(plain, "…") {
		t.Errorf("width 8: extreme width should ellipsis-truncate; got: %q", plain)
	}
	if strings.Contains(plain, " · ") {
		t.Errorf("width 8: no dangling separators at extreme widths; got: %q", plain)
	}
}

// TestFooterPrioritizesSafetyAtNarrowWidths: connection warnings, selection
// controls, and permission safety content are the last things to give way.
func TestFooterPrioritizesSafetyAtNarrowWidths(t *testing.T) {
	// Selection controls survive at a width where plain /help is long gone.
	m := footerFitsModel(t, 45)
	m.mainChat().selection = textSelection{
		Active: true,
		Anchor: selectionPoint{Line: 0, Col: 0},
		Cursor: selectionPoint{Line: 0, Col: 1},
	}
	plain := stripAnsiCSI(m.renderStatus())
	if !strings.Contains(plain, "esc") || !strings.Contains(plain, "clear") {
		t.Errorf("width 45 with selection active: esc/clear controls should survive; got: %q", plain)
	}

	// Connection warnings survive at a width where help and cloud are gone.
	m = footerFitsModel(t, 45)
	m.connState = agentclient.ConnStateReconnecting
	plain = stripAnsiCSI(m.renderStatus())
	if !strings.Contains(plain, "reconnecting") {
		t.Errorf("width 45 with reconnect in flight: warning should survive; got: %q", plain)
	}
}

// TestFooterErrMsgBypassesFitLadder: an error message renders verbatim (and
// multiline errors keep all their lines) — the fit ladder must not chop it.
func TestFooterErrMsgBypassesFitLadder(t *testing.T) {
	m := footerFitsModel(t, 20)
	m.errMsg = "line one\nline two\nline three"
	plain := stripAnsiCSI(m.renderStatus())
	for _, want := range []string{"line one", "line two", "line three"} {
		if !strings.Contains(plain, want) {
			t.Errorf("errMsg line %q lost; got: %q", want, plain)
		}
	}
}
