package agent

import (
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/inference/profilechain"
	"cercano/source/server/internal/llm"
	openaiadapter "cercano/source/server/internal/llm/openai"
	"cercano/source/server/internal/modelevidence"
	"cercano/source/server/internal/modelmetadata"
)

// These tests replay the recorded GLM failure through the REAL chain: the
// OpenAI-compatible adapter, shipped model evidence, and the route wrapper.
// Nothing sets a route or an output cap by hand.
//
// The recorded request (sub-agent aa7a6aa9, step 14, zai-org/GLM-5.3-Flash on
// DeepInfra) spent all 8,192 output tokens on thinking and produced no answer
// and no tool call. Resent on 2026-12-22 with a 32,768 limit, the same request
// thought for 12,652 tokens and then asked for two tool calls.

const glmThinkingModel = "zai-org/GLM-5.3-Flash"

// glmThinkingNeeds is how many output tokens the fixture model needs before it
// can act, taken from the replay above.
const glmThinkingNeeds = 12746

type glmThinkingRequest struct {
	MaxTokens int
	Tools     int
}

// glmThinkingServer behaves like the recorded endpoint. A request with too
// little room is cut off while the model is still thinking. A request with
// enough room thinks and then calls a tool; the request after that tool result
// answers. alwaysCutOff models a request that no supported limit can finish.
func glmThinkingServer(t *testing.T, alwaysCutOff bool) (*httptest.Server, *[]glmThinkingRequest) {
	t.Helper()
	var seen []glmThinkingRequest
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		var body struct {
			MaxTokens           int               `json:"max_tokens"`
			MaxCompletionTokens int               `json:"max_completion_tokens"`
			Tools               []json.RawMessage `json:"tools"`
			Messages            []struct {
				Role string `json:"role"`
			} `json:"messages"`
		}
		if err := json.Unmarshal(raw, &body); err != nil {
			t.Errorf("request body: %v", err)
		}
		limit := body.MaxTokens
		if limit == 0 {
			limit = body.MaxCompletionTokens
		}
		seen = append(seen, glmThinkingRequest{MaxTokens: limit, Tools: len(body.Tools)})
		afterTool := false
		for _, m := range body.Messages {
			if m.Role == "tool" {
				afterTool = true
			}
		}
		switch {
		case alwaysCutOff || (!afterTool && limit < glmThinkingNeeds):
			writeToolLoopSSE(w,
				`{"choices":[{"delta":{"reasoning_content":"The frame is built from the center direction. Next I must check"}}]}`,
				`{"choices":[{"delta":{},"finish_reason":"length"}],"usage":{"prompt_tokens":34553,"completion_tokens":`+itoa(limit)+`,"completion_tokens_details":{"reasoning_tokens":`+itoa(limit)+`}}}`,
				`[DONE]`,
			)
		case !afterTool:
			writeToolLoopSSE(w,
				`{"choices":[{"delta":{"reasoning_content":"I have enough room to finish the plan. Read the file."}}]}`,
				`{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"Read","arguments":"{}"}}]}}]}`,
				`{"choices":[{"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":34553,"completion_tokens":12746,"completion_tokens_details":{"reasoning_tokens":12652}}}`,
				`[DONE]`,
			)
		default:
			writeToolLoopSSE(w,
				`{"choices":[{"delta":{"content":"The geometry is written."}}]}`,
				`{"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":35000,"completion_tokens":9}}`,
				`[DONE]`,
			)
		}
	}))
	t.Cleanup(srv.Close)
	return srv, &seen
}

func itoa(n int) string {
	b, _ := json.Marshal(n)
	return string(b)
}

// glmThinkingProvider builds the production wrapper chain around the real
// adapter. endpoint is the identity the evidence is resolved for: the adapter
// talks to the fixture server, but the shipped table must be asked about the
// endpoint the profile names.
func glmThinkingProvider(t *testing.T, serverURL, endpoint string) inference.Provider {
	t.Helper()
	client := openaiadapter.NewClient(openaiadapter.Config{BaseURL: serverURL + "/v1", APIKey: "test", Model: glmThinkingModel})
	resolver := modelevidence.New(nil)
	guarded := profilechain.GuardVision(client, nil, func(model string) modelmetadata.Evidence {
		ev := resolver.Resolve(t.Context(), modelmetadata.Identity{BaseURL: endpoint, Model: model})
		// DeepInfra's index publishes this window for the model, and the
		// recorded request was budgeted against it. The test has no index.
		ev.ContextWindow = 1048576
		return ev
	})
	return profilechain.WithRoute(guarded, "deepinfra", "secondary")
}

// With the shipped DeepInfra entry, the first request already has room for the
// thinking, so the task continues instead of stopping at step 14.
func TestToolLoop_GLMThinkingHasRoomThroughRealChain(t *testing.T) {
	srv, seen := glmThinkingServer(t, false)
	read := &countingTool{name: "Read", perm: agenttools.PermR}

	result, err := RunToolLoop(t.Context(), ToolLoopInput{
		Provider: glmThinkingProvider(t, srv.URL, "https://api.deepinfra.com/v1/openai"),
		Registry: countRegistry(read), Permissions: bypassPerms(t),
		UserInput: "write the geometry", Model: glmThinkingModel,
	})
	if err != nil {
		t.Fatalf("the task must continue past the long thinking step, got %v (requests %+v)", err, *seen)
	}
	if len(*seen) != 2 {
		t.Fatalf("want 2 requests (think and call the tool, then answer), got %+v", *seen)
	}
	if got := (*seen)[0].MaxTokens; got != 32768 {
		t.Errorf("first request max_tokens = %d, want the shipped 32768", got)
	}
	if (*seen)[0].Tools == 0 {
		t.Error("the first request must still offer tools")
	}
	if read.calls != 1 {
		t.Errorf("Read ran %d times, want 1", read.calls)
	}
	if result.FinalText != "The geometry is written." {
		t.Errorf("final text = %q", result.FinalText)
	}
}

// When the model is still cut off while it thinks, the result is an honest
// failure: no thinking is reported as the reply, and no second request asks
// the model to "continue" its thinking with tools disabled.
//
// Before this change the recorded failures made two requests each, and the
// thinking came back as the reply text. One such task was reported as
// completed.
func TestToolLoop_GLMThinkingOnlyCutOffIsHonest(t *testing.T) {
	for _, tc := range []struct {
		name, endpoint string
		wantCap        int
	}{
		{"deepinfra at the shipped cap", "https://api.deepinfra.com/v1/openai", 32768},
		{"unlisted gateway at the default cap", "https://example.com/v1", 8192},
	} {
		t.Run(tc.name, func(t *testing.T) {
			srv, seen := glmThinkingServer(t, true)
			read := &countingTool{name: "Read", perm: agenttools.PermR}

			result, err := RunToolLoop(t.Context(), ToolLoopInput{
				Provider: glmThinkingProvider(t, srv.URL, tc.endpoint),
				Registry: countRegistry(read), Permissions: bypassPerms(t),
				UserInput: "write the geometry", Model: glmThinkingModel,
			})
			var le *llm.Error
			if !errors.As(err, &le) || le.Class != llm.ErrOutputTruncated {
				t.Fatalf("want typed ErrOutputTruncated, got %v", err)
			}
			if len(*seen) != 1 {
				t.Fatalf("want exactly 1 request (no tools-disabled continuation of thinking), got %+v", *seen)
			}
			if got := (*seen)[0].MaxTokens; got != tc.wantCap {
				t.Errorf("request max_tokens = %d, want %d", got, tc.wantCap)
			}
			// The loop fills an empty failed result with its own "task NOT
			// completed" note. The thinking itself must not be in it.
			if strings.Contains(result.FinalText, "The frame is built") {
				t.Errorf("thinking must not be reported as the reply, got %q", result.FinalText)
			}
			if !strings.Contains(result.FinalText, "NOT completed") {
				t.Errorf("the result must say the task is not completed, got %q", result.FinalText)
			}
			for _, m := range result.History {
				for _, b := range m.Blocks {
					if b.Type == llm.BlockText && strings.Contains(b.Text, "The frame is built") {
						t.Errorf("thinking must not enter the history as %s text", m.Role)
					}
				}
			}
			if !strings.Contains(err.Error(), "as thinking") {
				t.Errorf("the error must say the limit was used on thinking, got %q", err.Error())
			}
			if read.calls != 0 {
				t.Errorf("no tool may run, Read ran %d times", read.calls)
			}
		})
	}
}
