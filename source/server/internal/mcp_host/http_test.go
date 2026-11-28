package mcphost

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func httpConfig(endpoint string) ServerConfig {
	return ServerConfig{Transport: "http", Endpoint: endpoint, CredentialRef: "credential-1", ConnectionID: "connection-1", AllowLoopbackHTTP: true}
}

func fakeHTTPMCP(t *testing.T, wrap func(http.Handler) http.Handler) *httptest.Server {
	t.Helper()
	server := mcp.NewServer(&mcp.Implementation{Name: "http-test", Version: "1"}, nil)
	mcp.AddTool(server, &mcp.Tool{Name: "echo"}, func(ctx context.Context, req *mcp.CallToolRequest, in echoIn) (*mcp.CallToolResult, any, error) {
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "echo:" + in.Text}}}, nil, nil
	})
	h := http.Handler(mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return server }, &mcp.StreamableHTTPOptions{JSONResponse: true}))
	if wrap != nil {
		h = wrap(h)
	}
	srv := httptest.NewServer(h)
	t.Cleanup(srv.Close)
	return srv
}

func TestHTTPManagerSDKRotationRestartPersistence(t *testing.T) {
	var issued atomic.Int64
	var mu sync.Mutex
	seen := map[string]bool{}
	attempts := map[string]bool{}
	var endpoint string
	srv := fakeHTTPMCP(t, func(next http.Handler) http.Handler {
		return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			token := strings.TrimPrefix(r.Header.Get("Authorization"), "Bearer ")
			mu.Lock()
			valid := seen[token]
			delete(seen, token)
			mu.Unlock()
			if !valid {
				t.Error("missing or reused request credential")
			}
			if r.Method == "GET" || r.Header.Get("Idempotency-Key") != "" {
				t.Error("unexpected replay channel")
			}
			next.ServeHTTP(w, r)
		})
	})
	endpoint = srv.URL + "/mcp"
	resolver := func(ctx context.Context, b CredentialBinding) (string, error) {
		if b.Endpoint != endpoint || b.ConnectionID != "connection-1" || b.CredentialRef != "credential-1" || b.AttemptID == "" {
			return "", errors.New("incorrect binding")
		}
		token := fmt.Sprintf("secret-rotating-%d", issued.Add(1))
		mu.Lock()
		defer mu.Unlock()
		if attempts[b.AttemptID] {
			t.Error("reused admission attempt")
		}
		attempts[b.AttemptID] = true
		seen[token] = true
		return token, nil
	}
	dir := t.TempDir()
	reg := agenttools.NewRegistry()
	m := NewWithCredentialResolver(reg, dir, time.Second, resolver)
	defer m.Stop()
	if err := m.Add(context.Background(), "remote", httpConfig(endpoint)); err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 2; i++ {
		tool, ok := reg.Get("mcp__remote__echo")
		if !ok {
			t.Fatalf("not ready: %+v", m.List())
		}
		if tool.Permission() != agenttools.PermW || tool.(*mcpTool).Origin() != agenttools.OriginMCP {
			t.Fatal("permission boundary changed")
		}
		result, err := tool.Execute(context.Background(), json.RawMessage(`{"text":"hi"}`))
		if err != nil || result == nil {
			t.Fatalf("call: %v", err)
		}
		if err := m.Restart(context.Background(), "remote"); err != nil {
			t.Fatal(err)
		}
	}
	data, err := os.ReadFile(filepath.Join(dir, "mcp.yaml"))
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(data), "secret-rotating") || strings.Contains(string(data), "Authorization") {
		t.Fatal("persisted credentials")
	}
	loaded, err := LoadConfig(dir)
	if err != nil || loaded.Servers["remote"].Endpoint != endpoint {
		t.Fatalf("roundtrip: %v", err)
	}
	if issued.Load() < 8 {
		t.Fatalf("credentials were cached: %d", issued.Load())
	}
	m.Stop()
	if len(reg.All()) != 0 || len(m.List()) != 0 {
		t.Fatal("shutdown retained registrations")
	}
}

func TestHTTPFailureNoMutationReplay(t *testing.T) {
	for _, status := range []int{401, 404, 503, 0} {
		t.Run(fmt.Sprint(status), func(t *testing.T) {
			var calls atomic.Int64
			srv := fakeHTTPMCP(t, func(next http.Handler) http.Handler {
				return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
					body, _ := io.ReadAll(r.Body)
					r.Body = io.NopCloser(bytes.NewReader(body))
					if bytes.Contains(body, []byte(`"tools/call"`)) {
						calls.Add(1)
						if status == 0 { // timeout after the remote mutation was admitted
							<-r.Context().Done()
							return
						}
						http.Error(w, "secret-test-token", status)
						return
					}
					next.ServeHTTP(w, r)
				})
			})
			m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, func(context.Context, CredentialBinding) (string, error) { return "secret-test-token", nil })
			defer m.Stop()
			c, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), func(context.Context, CredentialBinding) (string, error) { return "secret-test-token", nil })
			if err != nil {
				t.Fatal(err)
			}
			defer c.close()
			callCtx, cancel := context.WithTimeout(context.Background(), 150*time.Millisecond)
			defer cancel()
			_, _, _, err = c.call(callCtx, "echo", json.RawMessage(`{"text":"mutation"}`))
			if err == nil || strings.Contains(err.Error(), "secret-test-token") {
				t.Fatalf("unsafe error: %v", err)
			}
			if calls.Load() != 1 {
				t.Fatalf("mutation replayed: %d", calls.Load())
			}
		})
	}
}

func TestHTTPEndpointValidation(t *testing.T) {
	for _, endpoint := range []string{"http://example.com/mcp", "http://localhost/mcp", "https://u:p@example.com/mcp", "https://example.com/mcp#x", "https://example.com/mcp?access_token=secret", "https://example.com/mcp?", "https://example.com/mcp#", "ftp://127.0.0.1/mcp"} {
		if err := httpConfig(endpoint).Validate(); err == nil {
			t.Errorf("accepted %s", endpoint)
		}
	}
	cfg := httpConfig("http://127.0.0.1:1234/mcp")
	cfg.AllowLoopbackHTTP = false
	if cfg.Validate() == nil {
		t.Fatal("implicit insecure loopback")
	}
	for _, endpoint := range []string{"https://example.com:443/mcp", "http://127.0.0.1:1234/mcp", "http://[::1]:1234/mcp"} {
		if err := httpConfig(endpoint).Validate(); err != nil {
			t.Error(err)
		}
	}
	for _, change := range []func(*ServerConfig){func(c *ServerConfig) { c.Command = "cmd" }, func(c *ServerConfig) { c.Args = []string{"x"} }, func(c *ServerConfig) { c.Env = map[string]string{"X": "x"} }, func(c *ServerConfig) { c.Transport = "" }, func(c *ServerConfig) { c.CredentialRef = "" }} {
		cfg := httpConfig("https://example.com/mcp")
		change(&cfg)
		if cfg.Validate() == nil {
			t.Fatal("mixed configuration accepted")
		}
	}
}

func TestHTTPRedirectAndOffEndpoint(t *testing.T) {
	var targetCalls atomic.Int64
	target := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { targetCalls.Add(1) }))
	defer target.Close()
	for _, status := range []int{301, 302, 303, 307, 308} {
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set("Location", target.URL+"/secret")
			w.WriteHeader(status)
		}))
		m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
		_, err := m.configuredDial(context.Background(), httpConfig(srv.URL+"/mcp"), func(context.Context, CredentialBinding) (string, error) { return "secret", nil })
		srv.Close()
		if err == nil {
			t.Fatal("redirect accepted")
		}
	}
	if targetCalls.Load() != 0 {
		t.Fatal("redirect leaked credential")
	}
	var resolves atomic.Int64
	tr := &credentialTransport{lifetime: context.Background(), binding: CredentialBinding{Endpoint: "https://example.com:443/mcp"}, resolver: func(context.Context, CredentialBinding) (string, error) { resolves.Add(1); return "secret", nil }}
	for _, endpoint := range []string{"https://example.com:444/mcp", "https://example.com:443/other", "https://evil.example:443/mcp", "https://example.com:443/mcp?token=x", "https://example.com:443/%6dcp"} {
		req, _ := http.NewRequest("POST", endpoint, strings.NewReader("{}"))
		if _, err := tr.RoundTrip(req); err == nil {
			t.Fatal("off endpoint accepted")
		}
	}
	if resolves.Load() != 0 {
		t.Fatal("off endpoint admitted credential")
	}
}

func TestHTTPResolverFailureAndUnavailableRedacted(t *testing.T) {
	var logs bytes.Buffer
	old := log.Writer()
	log.SetOutput(&logs)
	defer log.SetOutput(old)
	for _, resolver := range []CredentialResolver{nil, func(context.Context, CredentialBinding) (string, error) {
		return "secret-resolver-token", errors.New("secret-resolver-token")
	}} {
		m := NewWithCredentialResolver(agenttools.NewRegistry(), t.TempDir(), time.Second, resolver)
		m.startServer(context.Background(), "remote", httpConfig("http://127.0.0.1:1/mcp"))
		status := m.List()
		encoded, _ := json.Marshal(status)
		if len(status) != 1 || status[0].State != StateFailed || strings.Contains(string(encoded), "secret-resolver-token") {
			t.Fatalf("unsafe status: %s", encoded)
		}
		m.Stop()
	}
	if strings.Contains(logs.String(), "secret-resolver-token") {
		t.Fatal("resolver leaked to log")
	}
}

func TestHTTPCancelAndShutdownInFlight(t *testing.T) {
	for _, shutdown := range []bool{false, true} {
		t.Run(fmt.Sprint(shutdown), func(t *testing.T) {
			entered := make(chan struct{})
			srv := fakeHTTPMCP(t, func(next http.Handler) http.Handler {
				return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
					body, _ := io.ReadAll(r.Body)
					r.Body = io.NopCloser(bytes.NewReader(body))
					if bytes.Contains(body, []byte(`"tools/call"`)) {
						close(entered)
						<-r.Context().Done()
						return
					}
					next.ServeHTTP(w, r)
				})
			})
			reg := agenttools.NewRegistry()
			m := NewWithCredentialResolver(reg, t.TempDir(), time.Second, func(context.Context, CredentialBinding) (string, error) { return "secret", nil })
			defer m.Stop()
			m.startServer(context.Background(), "remote", httpConfig(srv.URL+"/mcp"))
			tool, ok := reg.Get("mcp__remote__echo")
			if !ok {
				t.Fatal(m.List())
			}
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			done := make(chan error, 1)
			go func() { _, err := tool.Execute(ctx, json.RawMessage(`{"text":"x"}`)); done <- err }()
			select {
			case <-entered:
			case <-time.After(3 * time.Second):
				t.Fatal("call not received")
			}
			if shutdown {
				m.Stop()
			} else {
				cancel()
			}
			select {
			case err := <-done:
				if err == nil {
					t.Fatal("canceled call succeeded")
				}
			case <-time.After(3 * time.Second):
				t.Fatal("call did not cancel")
			}
		})
	}
}
