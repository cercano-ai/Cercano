package conversation

import (
	"encoding/json"
	"strings"
	"unicode"
	"unicode/utf8"
)

// ChildOutcomesPrefix starts the host note that repeats sub-agent results in a
// user-role turn. SummaryPrefix starts a host summary, which can quote tool output.
const (
	ChildOutcomesPrefix = "Immediate child outcomes (child-authored claims are not independent verification)."
	SummaryPrefix       = "[conversation summary]\n"
	omittedImage        = "[Image omitted]"
)

// ExecutionMarker opens the first host turn of a chat that runs an approved plan.
const ExecutionMarker = "<host:execute-approved-plan/>"

// MessageText returns what a person or the assistant said in a saved turn, for a
// reader who may not see tool data. Anything not recognized is left out. The flat
// content column is used only by turns that have no blocks, because older writers
// could put tool output there.
func MessageText(t Turn) string {
	if t.Role == "system" && strings.HasPrefix(t.Content, ExecutionMarker) {
		return ExecutionMarker // clients need the fact that this is a plan run, not the plan
	}
	if t.Role != "user" && t.Role != "assistant" {
		return ""
	}
	text := t.Content
	if t.BlocksJSON != "" {
		text = blockMessageText(t.Role, t.BlocksJSON)
	}
	if strings.HasPrefix(text, ChildOutcomesPrefix) || strings.HasPrefix(text, SummaryPrefix) {
		return ""
	}
	return text
}

func blockMessageText(role, blocks string) string {
	var raw []json.RawMessage
	if json.Unmarshal([]byte(blocks), &raw) != nil {
		return ""
	}
	var out strings.Builder
	for _, block := range raw {
		kind, text := decodeTaskBlock(block)
		switch {
		case kind == "text":
			out.WriteString(text)
		case role != "user":
			// Reasoning, calls and unknown blocks sit beside assistant prose.
		case kind == "image":
			if last, _ := utf8.DecodeLastRuneInString(out.String()); out.Len() != 0 && !unicode.IsSpace(last) {
				out.WriteByte(' ')
			}
			out.WriteString(omittedImage)
		default:
			// A user turn holding a tool result, or anything unknown, is host
			// output: its text and images can repeat the result.
			return ""
		}
	}
	return out.String()
}
