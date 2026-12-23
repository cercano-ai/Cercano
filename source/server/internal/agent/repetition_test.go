package agent

import (
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/llm"
	"context"
	"errors"
	"fmt"
	"strings"
	"testing"
)

const repeatedSentence = "Let me check which process handles the request. I need to find the function that runs the worker. "

type repeatingProvider struct {
	lengthTextProvider
	calls int
}

func (p *repeatingProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.calls++
	return p.lengthTextProvider.StreamChat(ctx, req)
}
func TestToolLoopRepetition(t *testing.T) {
	p := &repeatingProvider{lengthTextProvider: lengthTextProvider{text: strings.Repeat(repeatedSentence, 194), stopReason: "length"}}
	result, err := RunToolLoop(t.Context(), ToolLoopInput{Provider: p, Registry: countRegistry(&countingTool{name: "Read", perm: agenttools.PermR}), Permissions: bypassPerms(t), UserInput: "trace the worker"})
	var le *llm.Error
	if !errors.As(err, &le) || le.Class != "output_repetition" || p.calls != 1 {
		t.Fatalf("calls=%d err=%v", p.calls, err)
	}
	if llm.Retryable(le.Class) || llm.Failoverable(le.Class, err) || strings.Contains(fmt.Sprint(result.History, result.FinalText, result.FinalBlocks), "which process") {
		t.Fatal("repetition must not be retried or retained")
	}
}

// The guard must find a loop for every passage length it covers, when the
// text arrives one byte at a time.
func TestRepetitionBoundaries(t *testing.T) {
	for _, period := range []int{32, 33, 97, 182, 512, 817, 1024} {
		unit := "This is a repeated sentence. " + strings.Repeat("x", period-len("This is a repeated sentence. "))
		var g proseGuard
		for i := 0; i < max(768, 8*period)+64; i++ {
			if g.feed(unit[i%period : i%period+1]) {
				goto detected
			}
		}
		t.Errorf("missed period %d", period)
	detected:
	}
}

// The shapes of the loops found in stored sub-agent replies (2026-12-22 scan):
// a sentence pair, paragraphs separated by blank lines, tab-indented lines,
// and a long multi-paragraph passage. Each has other text before the loop.
func TestRepetitionRecordedLoopShapes(t *testing.T) {
	for name, unit := range map[string]string{
		"sentence pair":       repeatedSentence,
		"paragraphs":          "Let me read those. Also let me check the `build` function's construction.\n\nLet me read pilot_approach.rs 40-110 and 499-575. Also let me check the `switch` function body to confirm it.\n\n",
		"tab-indented lines":  "And this is done via `got` whenever the file name matches the file path.\n\t",
		"long passage":        strings.Repeat("I'll continue marking tasks as done, focusing on the remaining items in Phase 3. ", 10) + "\n\n",
		"non-ASCII sentences": "我需要 检查 这个 函数 的 调用 路径。 让我 再 看一下 这个 文件 的 内容。 ",
	} {
		var g proseGuard
		if !g.feed("I traced the first call path and it is correct. Now the second one.\n\n" + strings.Repeat(unit, 40)) {
			t.Errorf("missed recorded loop shape: %s", name)
		}
	}
}

// Legitimate output that repeats must pass: a short repeat, repeated lines in
// a code fence, table rows, statements, structured data, and separator lines.
func TestRepetitionExclusions(t *testing.T) {
	for name, text := range map[string]string{
		"seven copies only":    strings.Repeat(repeatedSentence, 7),
		"inside a code fence":  "```go\n" + strings.Repeat(repeatedSentence, 100) + "\n```",
		"inside a tilde fence": "~~~\n" + strings.Repeat(repeatedSentence, 100) + "\n~~~",
		"table rows":           strings.Repeat("| 1 | "+repeatedSentence+" |\n", 100),
		"statements":           strings.Repeat("result = append(result, the next value in the list.Items);\n", 100),
		"structured data":      strings.Repeat(`{"name": "a value", "note": "This is one record. It has text."}`+"\n", 100),
		"indented block":       strings.Repeat("    This line is in an indented block. It is not prose.\n", 100),
		"separator line":       strings.Repeat(".     ", 900),
		"word list":            "I used the granted tools: " + strings.Repeat("Read, ", 1400),
	} {
		var g proseGuard
		if g.feed(text) {
			t.Errorf("unexpected match for %s", name)
		}
	}
}

// The guard reads prose only: the same text as tool-call input must pass, and
// the loop that follows it as prose must stop the stream early.
func TestGuardedStreamStopsBeforeEnd(t *testing.T) {
	raw := &scriptedStream{events: []llm.StreamEvent{{Type: llm.EventMessageStart}, {Type: llm.EventToolUseStart, ToolName: "Write"}, {Type: llm.EventToolUseInputDelta, TextDelta: strings.Repeat(repeatedSentence, 100)}, {Type: llm.EventToolUseStop}}}
	for range 194 {
		raw.events = append(raw.events, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: repeatedSentence})
	}
	var shown strings.Builder
	_, err := collectStream(t.Context(), raw, func(s string) { shown.WriteString(s) }, nil)
	if err == nil || shown.Len() == 0 || raw.idx >= 20 {
		t.Fatalf("err=%v, displayed=%d, read=%d", err, shown.Len(), raw.idx)
	}
}
