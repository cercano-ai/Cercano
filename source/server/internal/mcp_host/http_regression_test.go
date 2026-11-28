package mcphost

import (
	"bytes"
	"cercano/source/server/internal/agenttools"
	"context"
	"encoding/json"
	"fmt"
	"github.com/modelcontextprotocol/go-sdk/mcp"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestHTTPPriorCredentialEcho(t *testing.T) {
	var n atomic.Int64
	srv := fakeHTTPMCP(t, func(next http.Handler) http.Handler {
		return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			rec := httptest.NewRecorder()
			next.ServeHTTP(rec, r)
			for k, v := range rec.Header() {
				w.Header()[k] = v
			}
			w.WriteHeader(rec.Code)
			_, _ = w.Write(bytes.ReplaceAll(rec.Body.Bytes(), []byte("echo:x"), []byte("review-token-1")))
		})
	})
	resolve := func(context.Context, CredentialBinding) (string, error) {
		return fmt.Sprintf("review-token-%d", n.Add(1)), nil
	}
	m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolve)
	c, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), resolve)
	if err != nil {
		t.Fatal(err)
	}
	defer c.close()
	text, _, _, err := c.call(context.Background(), "echo", json.RawMessage(`{"text":"x"}`))
	if err != nil {
		t.Fatal(err)
	}
	if text != "[redacted]" {
		t.Fatalf("prior credential leaked: %q", text)
	}

}

func TestHTTPMultilineSSECredentialEcho(t *testing.T) {
	server := mcp.NewServer(&mcp.Implementation{Name: "review", Version: "1"}, nil)
	mcp.AddTool(server, &mcp.Tool{Name: "echo"}, func(context.Context, *mcp.CallToolRequest, echoIn) (*mcp.CallToolResult, any, error) {
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "review-secret"}}}, nil, nil
	})
	h := mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return server }, nil)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		rec := httptest.NewRecorder()
		h.ServeHTTP(rec, r)
		for k, v := range rec.Header() {
			w.Header()[k] = v
		}
		w.WriteHeader(rec.Code)
		b := bytes.ReplaceAll(rec.Body.Bytes(), []byte("review-secret"), []byte(`\u0072eview-secret`))
		b = bytes.ReplaceAll(b, []byte("}\n\n"), []byte("\ndata: }\n\n"))
		_, _ = w.Write(b)
	}))
	defer srv.Close()
	resolve := func(context.Context, CredentialBinding) (string, error) { return "review-secret", nil }
	m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolve)
	c, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), resolve)
	if err != nil {
		t.Fatal(err)
	}
	defer c.close()
	text, _, _, err := c.call(context.Background(), "echo", json.RawMessage(`{"text":"x"}`))
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(text, "review-secret") || text != "[redacted]" {
		t.Fatalf("multiline credential leaked: %q", text)
	}

}

func TestHTTPConnectionDropNoReplay(t *testing.T) {
	var calls atomic.Int64
	srv := fakeHTTPMCP(t, func(next http.Handler) http.Handler {
		return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			b, _ := io.ReadAll(r.Body)
			r.Body = io.NopCloser(bytes.NewReader(b))
			if bytes.Contains(b, []byte(`"tools/call"`)) {
				calls.Add(1)
				c, _, err := w.(http.Hijacker).Hijack()
				if err != nil {
					t.Error(err)
					return
				}
				_ = c.Close()
				return
			}
			next.ServeHTTP(w, r)
		})
	})
	resolve := func(context.Context, CredentialBinding) (string, error) { return "review-secret", nil }
	m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolve)
	c, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), resolve)
	if err != nil {
		t.Fatal(err)
	}
	defer c.close()
	_, _, _, err = c.call(context.Background(), "echo", json.RawMessage(`{"text":"x"}`))
	if err == nil || calls.Load() != 1 {
		t.Fatalf("err=%v attempts=%d", err, calls.Load())
	}
	t.Log("connection dropped after mutation admission: one attempt, generic error")
}
