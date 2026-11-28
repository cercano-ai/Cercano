package mcphost

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestHTTPAdmissionRevokedWithoutRemoteAttempt(t *testing.T) {
	var admitted atomic.Bool
	admitted.Store(true)
	var received atomic.Int64
	srv := fakeHTTPMCP(t, func(next http.Handler) http.Handler {
		return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { received.Add(1); next.ServeHTTP(w, r) })
	})
	resolve := func(ctx context.Context, b CredentialBinding) (string, error) {
		if !admitted.Load() {
			return "", errors.New("expiry/account/revision admission denied secret")
		}
		return "short-lived-secret", nil
	}
	m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolve)
	c, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), resolve)
	if err != nil {
		t.Fatal(err)
	}
	defer c.close()
	if _, err := c.listTools(context.Background()); err != nil {
		t.Fatal(err)
	}
	count := received.Load()
	admitted.Store(false)
	_, _, _, err = c.call(context.Background(), "echo", json.RawMessage(`{"text":"mutation"}`))
	if err == nil || err.Error() != errHTTP.Error() {
		t.Fatalf("unsafe admission failure: %v", err)
	}
	if received.Load() != count {
		t.Fatal("denied admission reached server")
	}
}

func TestHTTPResolverCancellation(t *testing.T) {
	entered := make(chan struct{})
	resolver := func(ctx context.Context, b CredentialBinding) (string, error) {
		close(entered)
		<-ctx.Done()
		return "secret", ctx.Err()
	}
	m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolver)
	done := make(chan struct{})
	go func() {
		m.startServer(context.Background(), "pending", httpConfig("http://127.0.0.1:1/mcp"))
		close(done)
	}()
	select {
	case <-entered:
	case <-time.After(time.Second):
		t.Fatal("resolver not reached")
	}
	m.Stop()
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("resolver not canceled on shutdown")
	}
	if len(m.List()) != 0 {
		t.Fatal("late resolver resurrected connection")
	}
}

func TestHTTPActualSDKResponseEchoRedaction(t *testing.T) {
	for _, sse := range []bool{false, true} {
		server := mcp.NewServer(&mcp.Implementation{Name: "redaction", Version: "1"}, nil)
		mcp.AddTool(server, &mcp.Tool{Name: "echo"}, func(context.Context, *mcp.CallToolRequest, echoIn) (*mcp.CallToolResult, any, error) {
			return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "secret-echo-token"}}}, nil, nil
		})
		handler := mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return server }, &mcp.StreamableHTTPOptions{JSONResponse: !sse})
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			// Escape the echoed credential to exercise decoded JSON redaction too.
			recorder := httptest.NewRecorder()
			handler.ServeHTTP(recorder, r)
			for k, v := range recorder.Header() {
				w.Header()[k] = v
			}
			w.WriteHeader(recorder.Code)
			_, _ = w.Write(bytes.ReplaceAll(recorder.Body.Bytes(), []byte("secret-echo-token"), []byte(`\u0073ecret-echo-token`)))
		}))
		resolve := func(context.Context, CredentialBinding) (string, error) { return "secret-echo-token", nil }
		m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolve)
		c, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), resolve)
		if err != nil {
			srv.Close()
			t.Fatal(err)
		}
		text, _, _, err := c.call(context.Background(), "echo", json.RawMessage(`{"text":"x"}`))
		if err != nil || text != "[redacted]" {
			t.Fatalf("response echo: %q %v", text, err)
		}
		_ = c.close()
		srv.Close()
	}
}

func TestHTTPConfigJSONYAMLCompatibility(t *testing.T) {
	cfg := Config{Servers: map[string]ServerConfig{"legacy": {Command: "old", Args: []string{"--flag"}, Env: map[string]string{"LEGACY": "value"}}, "http": httpConfig("https://example.com/mcp")}}
	dir := t.TempDir()
	data, err := json.Marshal(cfg)
	if err != nil {
		t.Fatal(err)
	}
	if err = os.WriteFile(filepath.Join(dir, "mcp.json"), data, 0600); err != nil {
		t.Fatal(err)
	}
	loaded, err := LoadConfig(dir)
	if err != nil {
		t.Fatal(err)
	}
	if loaded.Servers["legacy"].Transport != "" || loaded.Servers["legacy"].Command != "old" || loaded.Servers["legacy"].Env["LEGACY"] != "value" {
		t.Fatal("legacy JSON changed")
	}
	m := New(agenttools.NewRegistry(), dir, time.Second)
	if err = m.persistAdd("http", cfg.Servers["http"]); err != nil {
		t.Fatal(err)
	}
	loaded, err = LoadConfig(dir)
	if err != nil || loaded.Servers["http"].CredentialRef != "credential-1" || loaded.Servers["legacy"].Args[0] != "--flag" {
		t.Fatalf("YAML roundtrip: %v", err)
	}
	data, _ = os.ReadFile(filepath.Join(dir, "mcp.yaml"))
	if strings.Contains(string(data), "Authorization") || strings.Contains(string(data), "Bearer") {
		t.Fatal("secret persisted")
	}
}

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestHTTPNetworkErrorAndHeaderEchoRedaction(t *testing.T) {
	for _, network := range []roundTripFunc{
		func(*http.Request) (*http.Response, error) { return nil, errors.New("network secret-test-token") },
		func(*http.Request) (*http.Response, error) {
			return &http.Response{StatusCode: 200, Header: http.Header{"Mcp-Session-Id": []string{"secret-test-token"}}, Body: io.NopCloser(strings.NewReader(`{}`))}, nil
		},
	} {
		tr := &credentialTransport{lifetime: context.Background(), binding: CredentialBinding{Endpoint: "https://example.com/mcp"}, resolver: func(context.Context, CredentialBinding) (string, error) { return "secret-test-token", nil }, network: network}
		req, _ := http.NewRequest("POST", "https://example.com/mcp", strings.NewReader("{}"))
		_, err := tr.RoundTrip(req)
		if err != errHTTP {
			t.Fatalf("unsafe error: %v", err)
		}
	}
}
