package agent

import (
	"bytes"
	"encoding/json"
	"reflect"
	"testing"

	"cercano/source/server/internal/llm"
)

func persistedCheckpoint(t *testing.T, c *LoopCheckpoint) *LoopCheckpoint {
	t.Helper()
	raw, err := EncodeLoopCheckpoint(c)
	if err != nil {
		t.Fatal(err)
	}
	out, err := DecodeLoopCheckpoint(raw)
	if err != nil {
		t.Fatal(err)
	}
	return out
}
func TestCheckpointCodecOpaqueRoundtrip(t *testing.T) {
	block := llm.Block{Type: llm.BlockToolUse, ToolInput: json.RawMessage(" { \"x\": 9007199254740993 } \n"), ReasoningData: "opaque", ProviderExtras: map[string]any{"raw": json.RawMessage(` { "a": 1 } `), "bytes": []byte{0, 255}, "number": json.Number("9007199254740993"), "nested": map[string]any{"list": []any{"opaque", int64(42)}}}}
	c := &LoopCheckpoint{Reason: "tokens", history: []llm.Message{{Role: llm.RoleAssistant, Blocks: []llm.Block{block}}}, pending: &loopPending{response: llm.ChatResponse{Blocks: []llm.Block{block}}, calls: []llm.Block{block}, results: []llm.Block{{Type: llm.BlockToolResult, Content: "partial"}}}, contextWindow: 32768, contextWindowKnown: true, iterations: 3, cumulativeIn: 21, cumulativeOut: 9, progress: executionProgress{detect: true, repeated: 2, observations: map[[32]byte][32]byte{{1}: {2}}}}
	out := persistedCheckpoint(t, c)
	if !reflect.DeepEqual(c, out) {
		t.Fatalf("lossy codec\n%#v\n%#v", c, out)
	}
	raw, err := EncodeLoopCheckpoint(c)
	if err != nil {
		t.Fatal(err)
	}
	for _, bad := range [][]byte{nil, []byte("CERCANO-LOOP-2\n"), raw[:len(raw)/2], append(bytes.Clone(raw), 1)} {
		if _, err := DecodeLoopCheckpoint(bad); err == nil {
			t.Fatal("accepted corrupt/unknown checkpoint")
		}
	}
	c.history[0].Blocks[0].ProviderExtras["closure"] = func() {}
	if _, err := EncodeLoopCheckpoint(c); err == nil {
		t.Fatal("serialized live closure")
	}
}
