package openai

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"cercano/source/server/internal/llm"
)

// captureChatServer records the raw JSON body of every chat completion request
// and answers with a minimal successful response.
func captureChatServer(t *testing.T) (*httptest.Server, *[]string) {
	t.Helper()
	bodies := &[]string{}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, err := io.ReadAll(r.Body)
		if err != nil {
			t.Errorf("read body: %v", err)
		}
		*bodies = append(*bodies, string(b))
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1}}`))
	}))
	t.Cleanup(srv.Close)
	return srv, bodies
}

func imageMessages() []llm.Message {
	return []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{
		{Type: llm.BlockText, Text: "what is this?"},
		{Type: llm.BlockImage, MediaType: "image/png", ImageData: "AAAA"},
	}}}
}

// TestChatPerModelVisionGate reproduces the image-strip mismatch: the strip
// decision must follow the model actually used for the request, not a flag
// frozen at client construction from the profile's configured chat model.
//
// A cloud profile serves a text-only chat model ("chat-text") while the vision
// tier resolves a different, vision-capable model ("vision-model") on the same
// endpoint. The old build-time flag evaluated only "chat-text", so every
// request — including the one bound for "vision-model" — had its image
// replaced with the omission stub, and the vision model answered that no image
// was provided.
func TestChatPerModelVisionGate(t *testing.T) {
	srv, bodies := captureChatServer(t)
	c := NewClient(Config{
		BaseURL: srv.URL + "/v1", APIKey: "k", Model: "chat-text",
		ModelSupportsVision: func(model string) bool { return model == "vision-model" },
	})

	// Vision-tier request: the per-request model has confirmed image support,
	// so the wire request must carry the image part.
	if _, err := c.Chat(context.Background(), llm.ChatRequest{Model: "vision-model", Messages: imageMessages()}); err != nil {
		t.Fatal(err)
	}
	if len(*bodies) != 1 {
		t.Fatalf("recorded %d bodies, want 1", len(*bodies))
	}
	if !strings.Contains((*bodies)[0], `"image_url"`) {
		t.Fatal("vision-capable request model lost its image part")
	}
	if !strings.Contains((*bodies)[0], "data:image/png;base64,AAAA") {
		t.Fatal("image part missing the inline data URI")
	}

	// Chat-tier request: no model override, so the effective model is the
	// configured text-only chat model — the image is stripped to the stub.
	if _, err := c.Chat(context.Background(), llm.ChatRequest{Messages: imageMessages()}); err != nil {
		t.Fatal(err)
	}
	if len(*bodies) != 2 {
		t.Fatalf("recorded %d bodies, want 2", len(*bodies))
	}
	if strings.Contains((*bodies)[1], "image_url") {
		t.Fatal("text-only request model must not receive an image part")
	}
	if !strings.Contains((*bodies)[1], "image(s) omitted") {
		t.Fatal("text-only request model should receive the omission stub")
	}

	// Capabilities remains a static report for the configured chat model.
	if c.Capabilities().SupportsVision {
		t.Fatal("chat model without vision evidence advertised vision")
	}
}

// TestChatPerModelVisionGateFallsBackToStaticFlag keeps the local-runtime
// contract: with no per-model predicate, the static SupportsVision flag
// decides, exactly as before.
func TestChatPerModelVisionGateFallsBackToStaticFlag(t *testing.T) {
	srv, bodies := captureChatServer(t)
	textOnly := NewClient(Config{BaseURL: srv.URL + "/v1", APIKey: "k", Model: "m", SupportsVision: false})
	if _, err := textOnly.Chat(context.Background(), llm.ChatRequest{Model: "vision-model", Messages: imageMessages()}); err != nil {
		t.Fatal(err)
	}
	if strings.Contains((*bodies)[0], "image_url") {
		t.Fatal("static-flag client with vision=false must strip images even under a model override")
	}

	srv2, bodies2 := captureChatServer(t)
	vision := NewClient(Config{BaseURL: srv2.URL + "/v1", APIKey: "k", Model: "m", SupportsVision: true})
	if _, err := vision.Chat(context.Background(), llm.ChatRequest{Messages: imageMessages()}); err != nil {
		t.Fatal(err)
	}
	if !strings.Contains((*bodies2)[0], `"image_url"`) {
		t.Fatal("static-flag client with vision=true must keep images")
	}

	// The wire model field still honors the per-request override.
	var probe struct {
		Model string `json:"model"`
	}
	if err := json.Unmarshal([]byte((*bodies)[0]), &probe); err != nil {
		t.Fatal(err)
	}
	if probe.Model != "vision-model" {
		t.Fatalf("wire model = %q, want the request override", probe.Model)
	}
}
