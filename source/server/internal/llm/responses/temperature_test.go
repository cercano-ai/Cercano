package responses

import (
	"context"
	"io"
	"net/http"
	"strings"
	"testing"

	"cercano/source/server/internal/llm"
)

// OpenAI documents gpt-6.2-sol and gpt-6.2-astra as not accepting temperature
// on the API. The adapter must withhold it, so no request is spent on the
// rejection.
func TestDeclaredTemperatureUnsupportedIsNeverSent(t *testing.T) {
	for _, stream := range []bool{false, true} {
		t.Run(map[bool]string{false: "chat", true: "stream"}[stream], func(t *testing.T) {
			var bodies []string
			c := NewClient(Config{APIKey: "k"})
			c.http = attemptDoer(func(r *http.Request) (*http.Response, error) {
				b, _ := io.ReadAll(r.Body)
				bodies = append(bodies, string(b))
				status, payload := 200, `{"id":"r","status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1}}`
				switch {
				case strings.Contains(string(b), `"temperature"`):
					status, payload = 400, `{"error":{"message":"Unsupported parameter: temperature","type":"invalid_request_error"}}`
				case stream:
					payload = "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n"
				}
				return &http.Response{StatusCode: status, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(payload))}, nil
			})
			zero := 0.0
			req := llm.ChatRequest{Model: "gpt-6.2-sol", Temperature: &zero,
				Messages: []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: "hi"}}}}}
			var err error
			if stream {
				var rd llm.StreamReader
				if rd, err = c.StreamChat(context.Background(), req); err == nil {
					rd.Close()
				}
			} else {
				_, err = c.Chat(context.Background(), req)
			}
			if err != nil {
				t.Fatal(err)
			}
			if len(bodies) != 1 || strings.Contains(bodies[0], `"temperature"`) {
				t.Fatalf("want one temperature-free request, got %d: %v", len(bodies), bodies)
			}
		})
	}
}
