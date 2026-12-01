package ui

import (
	"os/exec"
	"regexp"
	"runtime"
	"strings"

	tea "charm.land/bubbletea/v2"
	"github.com/charmbracelet/x/ansi"
)

type selectionPoint struct {
	Line int
	Col  int
}

type textSelection struct {
	Active   bool
	Dragging bool
	Anchor   selectionPoint
	Cursor   selectionPoint
}

func plainLines(content string) []string {
	return strings.Split(ansi.Strip(content), "\n")
}

func (s textSelection) empty() bool {
	return s.Anchor == s.Cursor
}

func (s textSelection) hasRange() bool {
	return s.Active && !s.empty()
}

func (s textSelection) ordered() (selectionPoint, selectionPoint) {
	a, b := s.Anchor, s.Cursor
	if beforePoint(b, a) {
		return b, a
	}
	return a, b
}

func beforePoint(a, b selectionPoint) bool {
	if a.Line != b.Line {
		return a.Line < b.Line
	}
	return a.Col < b.Col
}

func (s textSelection) lineRange(line, width int) (int, int, bool) {
	if !s.hasRange() {
		return 0, 0, false
	}
	start, end := s.ordered()
	if line < start.Line || line > end.Line {
		return 0, 0, false
	}
	switch {
	case start.Line == end.Line:
		return clampInt(start.Col, 0, width), clampInt(end.Col, 0, width), start.Col != end.Col
	case line == start.Line:
		return clampInt(start.Col, 0, width), width, start.Col < width
	case line == end.Line:
		return 0, clampInt(end.Col, 0, width), end.Col > 0
	default:
		return 0, width, width > 0
	}
}

// The selection background is laid UNDER existing text so syntax colors show
// through, like a native selection rather than a flat one-color block. The SGR
// itself comes from the active theme so selection contrast is part of the theme
// contract instead of a render-layer color literal.

var ansiSGRRe = regexp.MustCompile("\x1b\\[[0-9;:]*m")

// overlayBackground paints a styled line without changing its foreground or
// text attributes. Reassert the background after every SGR, since both resets
// and explicit background colors in the line can override it.
func overlayBackground(line, bg string) string {
	return bg + ansiSGRRe.ReplaceAllStringFunc(line, func(sgr string) string {
		return sgr + bg
	}) + "\x1b[0m"
}

// highlightRange overlays the selection background on the visible columns
// [start,end) of an already-styled line, preserving the per-character foreground
// colors. The selection background is re-asserted after every SGR so inner
// style changes — including background fills — don't drop or override it.
func highlightRange(line string, start, end int, selectionBg string) string {
	w := ansi.StringWidth(line)
	if start < 0 {
		start = 0
	}
	if end > w {
		end = w
	}
	if start >= end {
		return line
	}
	before := ansi.Cut(line, 0, start)
	mid := overlayBackground(ansi.Cut(line, start, end), selectionBg)
	after := ansi.Cut(line, end, w)
	return before + mid + after
}

func isSelectionCopyKey(msg tea.KeyPressMsg) bool {
	key := msg.Key()
	if key.Code != 'c' && key.Code != 'C' && key.BaseCode != 'c' && key.BaseCode != 'C' {
		return false
	}
	return key.Mod.Contains(tea.ModSuper) || key.Mod.Contains(tea.ModMeta)
}

func selectionClipboardCmd(text string) tea.Cmd {
	return tea.Batch(tea.SetClipboard(text), pbcopyCmd(text))
}

func pbcopyCmd(text string) tea.Cmd {
	return func() tea.Msg {
		if runtime.GOOS != "darwin" {
			return nil
		}
		cmd := exec.Command("/usr/bin/pbcopy")
		cmd.Stdin = strings.NewReader(text)
		_ = cmd.Run()
		return nil
	}
}

func maxInt(a, b int) int {
	if a > b {
		return a
	}
	return b
}
