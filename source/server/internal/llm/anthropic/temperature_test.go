package anthropic

import (
	"context"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/llm"
)

// tempRejectingWire rejects every request that carries a temperature, as the
// newer Claude models do, and otherwise answers in the requested shape.
func tempRejectingWire(bodies *[]string) admissionWire {
	return func(r *http.Request) (*http.Response, error) {
		b, _ := io.ReadAll(r.Body)
		body := string(b)
		*bodies = append(*bodies, body)
		reply := func(status int, kind, payload string) (*http.Response, error) {
			return &http.Response{StatusCode: status, Header: http.Header{"Content-Type": []string{kind}}, Body: io.NopCloser(strings.NewReader(payload))}, nil
		}
		switch {
		case strings.Contains(body, `"temperature"`):
			return reply(400, "application/json", `{"type":"error","error":{"type":"invalid_request_error","message":"`+"`temperature`"+` is deprecated for this model."}}`)
		case strings.Contains(body, `"stream":true`):
			return reply(200, "text/event-stream", sseFixture)
		}
		return messageResponse(), nil
	}
}

// sendWithTemperature issues one greedy request and drains a stream to its end.
func sendWithTemperature(t *testing.T, c *Client, model string, stream bool) error {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	zero := 0.0
	req := ChatRequest{Model: model, MaxTokens: 10, Temperature: &zero,
		Messages: []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: "hi"}}}}}
	if !stream {
		_, err := c.Chat(ctx, req)
		return err
	}
	r, err := c.StreamChat(ctx, req)
	if err != nil {
		return err
	}
	defer r.Close()
	text := ""
	for {
		ev, ok, err := r.Next()
		if err != nil {
			return err
		}
		if !ok {
			break
		}
		text += ev.TextDelta
	}
	if !strings.Contains(text, "Hi") {
		t.Fatalf("stream text = %q, want the fixture reply", text)
	}
	return nil
}

// Sub-agents stream and always ask for temperature 0. A model that is not in
// the shipped table must still recover: retry once without, then remember.
func TestStreamChat_RetriesWithoutRejectedTemperature(t *testing.T) {
	var bodies []string
	c := fakeMessages(Config{APIKey: "fake"}, tempRejectingWire(&bodies))
	if err := sendWithTemperature(t, c, "claude-unlisted-9", true); err != nil {
		t.Fatalf("stream must recover from the temperature rejection: %v", err)
	}
	if len(bodies) != 2 || strings.Contains(bodies[1], `"temperature"`) {
		t.Fatalf("want rejected request then a temperature-free retry, got %d: %v", len(bodies), bodies)
	}
	bodies = nil
	if err := sendWithTemperature(t, c, "claude-unlisted-9", true); err != nil {
		t.Fatal(err)
	}
	if len(bodies) != 1 || strings.Contains(bodies[0], `"temperature"`) {
		t.Fatalf("want one temperature-free request once remembered, got %d: %v", len(bodies), bodies)
	}
}

// A different 400 on a stream is not a temperature rejection. The adapter must
// surface it unchanged and must not send a second request.
func TestStreamChat_DoesNotRetryUnrelatedRejection(t *testing.T) {
	calls := 0
	c := fakeMessages(Config{APIKey: "fake"}, func(*http.Request) (*http.Response, error) {
		calls++
		return &http.Response{StatusCode: 400, Header: http.Header{"Content-Type": []string{"application/json"}}, Body: io.NopCloser(strings.NewReader(`{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: must be positive"}}`))}, nil
	})
	err := sendWithTemperature(t, c, "claude-unlisted-9", true)
	if err == nil || !strings.Contains(err.Error(), "max_tokens") || calls != 1 {
		t.Fatalf("want the unrelated 400 after one request, got err=%v calls=%d", err, calls)
	}
}

// A model the shipped table declares as rejecting temperature never receives
// one, so no request is wasted on the rejection.
func TestDeclaredTemperatureUnsupportedIsNeverSent(t *testing.T) {
	for _, stream := range []bool{false, true} {
		t.Run(map[bool]string{false: "chat", true: "stream"}[stream], func(t *testing.T) {
			var bodies []string
			c := fakeMessages(Config{APIKey: "fake"}, tempRejectingWire(&bodies))
			if err := sendWithTemperature(t, c, "claude-haiku-5-5", stream); err != nil {
				t.Fatal(err)
			}
			if len(bodies) != 1 || strings.Contains(bodies[0], `"temperature"`) {
				t.Fatalf("want one temperature-free request, got %d: %v", len(bodies), bodies)
			}
		})
	}
}
