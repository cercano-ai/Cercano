package anthropic

import (
	"encoding/json"
	"testing"

	"cercano/source/server/internal/llm"
)

// The Messages API requires every tool_result of a user message to come FIRST
// in its content array, and an image belonging to a tool result to be NESTED
// inside that tool_result's content — not to sit beside it as a top-level
// block. The tool loop emits image-bearing results as sibling blocks
// ([result A, image A, result B, image B]); with two parallel image tools the
// second result then hides behind the first image and the API rejects the
// request with "tool_use ids were found without tool_result blocks
// immediately after" (observed live, conversation 53d82da4). The adapter must
// normalize the wire shape, so replayed histories heal too.
// https://platform.claude.com/docs/en/agents-and-tools/tool-use/handle-tool-calls

// wireBlocks marshals one converted message and returns its content array as
// loosely-typed JSON for shape assertions.
func wireBlocks(t *testing.T, msgs []llm.Message, idx int) []map[string]any {
	t.Helper()
	out := messagesToSDK(msgs)
	if len(out) <= idx {
		t.Fatalf("converted %d messages, want at least %d", len(out), idx+1)
	}
	raw, err := json.Marshal(out[idx])
	if err != nil {
		t.Fatal(err)
	}
	var m struct {
		Content []map[string]any `json:"content"`
	}
	if err := json.Unmarshal(raw, &m); err != nil {
		t.Fatal(err)
	}
	return m.Content
}

func img() llm.Block {
	return llm.Block{Type: llm.BlockImage, MediaType: "image/png", ImageData: "aGk="}
}

func TestUserToolResultsComeFirstWithNestedImages(t *testing.T) {
	msgs := []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{
		{Type: llm.BlockToolResult, ToolUseRef: "toolu_A", Content: "shot A"},
		img(),
		{Type: llm.BlockToolResult, ToolUseRef: "toolu_B", Content: "shot B"},
		img(),
	}}}
	content := wireBlocks(t, msgs, 0)
	if len(content) != 2 {
		t.Fatalf("content blocks = %d, want exactly the 2 tool_results (images nested), got %v", len(content), content)
	}
	for i, wantID := range []string{"toolu_A", "toolu_B"} {
		b := content[i]
		if b["type"] != "tool_result" || b["tool_use_id"] != wantID {
			t.Fatalf("content[%d] = %v, want tool_result for %s", i, b, wantID)
		}
		nested, _ := b["content"].([]any)
		var hasImage bool
		for _, n := range nested {
			if nb, _ := n.(map[string]any); nb != nil && nb["type"] == "image" {
				hasImage = true
			}
		}
		if !hasImage {
			t.Errorf("tool_result %s must carry its image nested in content, got %v", wantID, b["content"])
		}
	}
}

func TestUserTextStaysAfterToolResults(t *testing.T) {
	msgs := []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{
		{Type: llm.BlockText, Text: "user interjection"},
		{Type: llm.BlockToolResult, ToolUseRef: "toolu_A", Content: "ok"},
	}}}
	content := wireBlocks(t, msgs, 0)
	if len(content) != 2 || content[0]["type"] != "tool_result" || content[1]["type"] != "text" {
		t.Fatalf("want [tool_result, text], got %v", content)
	}
}

func TestUserMessageWithoutToolResultsUnchanged(t *testing.T) {
	msgs := []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{
		{Type: llm.BlockText, Text: "look:"},
		img(),
	}}}
	content := wireBlocks(t, msgs, 0)
	if len(content) != 2 || content[0]["type"] != "text" || content[1]["type"] != "image" {
		t.Fatalf("a user message without tool_results must keep its block order, got %v", content)
	}
}
