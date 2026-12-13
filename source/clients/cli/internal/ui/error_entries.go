package ui

import (
	"strings"
	"unicode"

	"github.com/charmbracelet/x/ansi"
)

// errorEntryText sanitizes raw error prose for scrollback, mirroring
// inputRequestText: control characters (except \n and \t) and ANSI escapes
// are stripped so stream/tool payloads can't corrupt the transcript.
func errorEntryText(text string) string {
	return strings.Map(func(r rune) rune {
		if unicode.IsControl(r) && r != '\n' && r != '\t' {
			return -1
		}
		return r
	}, ansi.Strip(text))
}

// errorCalloutLabel maps a sanitized error body to the short bold label shown
// in the red callout rail. Known producer prefixes map to dedicated labels so
// the failure source stays legible at a glance; anything else falls back to
// the generic "Error". The body keeps the raw text — the label only reframes
// it, so no information is dropped.
func errorCalloutLabel(body string) string {
	s := strings.TrimSpace(body)
	s = strings.TrimPrefix(s, "⚠ ")
	switch {
	case strings.HasPrefix(s, "stream error: "):
		return "⚠ Stream error"
	case strings.HasPrefix(s, "tool error: "):
		return "⚠ Tool error"
	case s == "error: agent unavailable":
		return "⚠ Agent unavailable"
	case strings.HasPrefix(s, "error: "):
		return "⚠ Error"
	case strings.HasPrefix(s, "export failed: "):
		return "⚠ Export failed"
	case strings.HasPrefix(s, "resume failed: "):
		return "⚠ Resume failed"
	case strings.HasPrefix(s, taskDisconnectPrefix):
		return "⚠ Task feed lost"
	}
	// "<source> failed: …" producers (permission decision, context-regen,
	// elide-context, sub-agent, …) derive their label from the named source
	// so each failure keeps its own heading.
	if head, _, ok := strings.Cut(s, " failed:"); ok {
		head = strings.TrimSpace(head)
		if head != "" && !strings.ContainsAny(head, "\n:") {
			return "⚠ " + upperFirst(head) + " failed"
		}
	}
	return "⚠ Error"
}

// upperFirst capitalizes the first rune of s, leaving the rest untouched.
func upperFirst(s string) string {
	if s == "" {
		return s
	}
	r := []rune(s)
	r[0] = unicode.ToUpper(r[0])
	return string(r)
}

// newErrorEntry builds a sanitized RoleSystem entry tagged for the red error
// callout. A leading "⚠ " is dropped so the glyph prints exactly once (the
// label carries it); the rest of the raw text is preserved as the body.
func newErrorEntry(raw string) *Entry {
	body := strings.TrimSpace(errorEntryText(raw))
	body = strings.TrimSpace(strings.TrimPrefix(body, "⚠ "))
	return &Entry{Role: RoleSystem, Content: body, errorCallout: true}
}

// warningCalloutLabel maps a sanitized warning body to the short bold label
// shown in the yellow warning rail. Provider retry narration ("… server busy —
// trying once more") gets a dedicated retry label so the moment reads as
// transient rather than fatal; any other warning falls back to the generic
// "Notice". The body keeps the raw text — the label only reframes it, so no
// information is dropped.
func warningCalloutLabel(body string) string {
	s := strings.TrimSpace(body)
	s = strings.TrimPrefix(s, "⚠ ")
	if strings.Contains(s, "— trying once more") {
		return "⚠ Provider retrying"
	}
	return "⚠ Notice"
}

// newWarningEntry builds a sanitized RoleSystem entry tagged for the yellow
// warning callout (same layout as the red error rail, Warn styling instead).
// A leading "⚠ " is dropped so the glyph prints exactly once (the label
// carries it); the rest of the raw text is preserved as the body.
func newWarningEntry(raw string) *Entry {
	body := strings.TrimSpace(errorEntryText(raw))
	body = strings.TrimSpace(strings.TrimPrefix(body, "⚠ "))
	return &Entry{Role: RoleSystem, Content: body, warningCallout: true}
}
