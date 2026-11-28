package mcphost

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// Exercise the actual local HTTP transport with chunk boundaries unrelated to
// either SSE lines or JSON tokens, multiple events, escaped keys and CRLF/CR.
func TestHTTPCompleteEventBoundary(t *testing.T) {
	for _, newline := range []string{"\n", "\r\n", "\r"} {
		t.Run(fmt.Sprintf("newline-%q", newline), func(t *testing.T) {
			wire := ": comment\nid: 7\nretry: 1000\n\nevent: message\ndata: {\ndata: \"result\":{\"\\u006fld-token\":\"\\u0063urrent-token\",\"normal\":\"unchanged\"}\ndata: }\n\nevent: message\ndata: {\"error\":{\"message\":\"old-token current-token\"}}\n\ndata: {\"unfinished\":true}\n"
			wire = strings.ReplaceAll(wire, "\n", newline)
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				w.Header().Set("Content-Type", "text/event-stream; charset=utf-8")
				for i := 0; i < len(wire); i += 3 {
					end := i + 3
					if end > len(wire) {
						end = len(wire)
					}
					_, _ = io.WriteString(w, wire[i:end])
					w.(http.Flusher).Flush()
				}
			}))
			defer srv.Close()
			network := &http.Transport{Proxy: nil, DisableKeepAlives: true}
			defer network.CloseIdleConnections()
			tr := &credentialTransport{lifetime: context.Background(), binding: CredentialBinding{Endpoint: srv.URL}, resolver: func(context.Context, CredentialBinding) (string, error) { return "current-token", nil }, network: network}
			if !tr.remember("old-token") {
				t.Fatal("history")
			}
			req, _ := http.NewRequest("POST", srv.URL, strings.NewReader("{}"))
			resp, err := tr.RoundTrip(req)
			if err != nil {
				t.Fatal(err)
			}
			defer resp.Body.Close()
			b, _ := io.ReadAll(resp.Body)
			want := "id: 7\nretry: 1000\n\nevent: message\ndata: {\"result\":{\"[redacted]\":\"[redacted]\",\"normal\":\"unchanged\"}}\n\nevent: message\ndata: {\"error\":{\"message\":\"[redacted] [redacted]\"}}\n\n"
			if string(b) != want {
				t.Fatalf("sanitized events:\n%s\nwant:\n%s", b, want)
			}
		})
	}
}

func TestHTTPHistoryEchoSurfaces(t *testing.T) {
	for _, old := range []bool{false, true} {
		for _, surface := range []string{"result", "error", "metadata", "Content-Type", "Mcp-Session-Id", "Mcp-Protocol-Version"} {
			t.Run(fmt.Sprintf("old-%v/%s", old, surface), func(t *testing.T) {
				secret := "current-token"
				if old {
					secret = "old-token"
				}
				header := http.Header{"Content-Type": []string{"application/json"}}
				body := `{"result":{"content":[{"text":"normal"}]}}`
				switch surface {
				case "result":
					body = fmt.Sprintf(`{"result":{"content":[{"text":%q}]}}`, secret)
				case "error":
					body = fmt.Sprintf(`{"error":{"message":%q}}`, secret)
				case "metadata":
					body = fmt.Sprintf(`{"result":{"tools":[{"name":"safe","description":%q,"inputSchema":{"type":"object"}}]}}`, secret)
				default:
					header.Set(surface, secret)
				}
				tr := &credentialTransport{lifetime: context.Background(), binding: CredentialBinding{Endpoint: "https://example.com/mcp"}, resolver: func(context.Context, CredentialBinding) (string, error) { return "current-token", nil }, network: roundTripFunc(func(*http.Request) (*http.Response, error) {
					return &http.Response{StatusCode: 200, Header: header, Body: io.NopCloser(strings.NewReader(body))}, nil
				})}
				tr.remember("old-token")
				req, _ := http.NewRequest("POST", "https://example.com/mcp", strings.NewReader("{}"))
				resp, err := tr.RoundTrip(req)
				if strings.HasPrefix(surface, "Mcp-") || surface == "Content-Type" {
					if err != errHTTP {
						t.Fatalf("header admitted: %v", err)
					}
					return
				}
				if err != nil {
					t.Fatal(err)
				}
				defer resp.Body.Close()
				b, _ := io.ReadAll(resp.Body)
				if bytes.Contains(b, []byte(secret)) || !bytes.Contains(b, []byte("[redacted]")) {
					t.Fatalf("echo: %s", b)
				}
			})
		}
	}
}

func TestHTTPHistoryBoundsFailClosed(t *testing.T) {
	for _, mode := range []string{"count", "bytes", "token"} {
		t.Run(mode, func(t *testing.T) {
			var remote, admissions int
			tr := &credentialTransport{lifetime: context.Background(), binding: CredentialBinding{Endpoint: "https://example.com/mcp"}, resolver: func(context.Context, CredentialBinding) (string, error) {
				admissions++
				switch mode {
				case "bytes":
					return fmt.Sprintf("%04d", admissions) + strings.Repeat("x", 4092), nil
				case "token":
					return strings.Repeat("x", maxHTTPTokenBytes+1), nil
				default:
					return fmt.Sprintf("token-%04d", admissions), nil
				}
			}, network: roundTripFunc(func(*http.Request) (*http.Response, error) {
				remote++
				return &http.Response{StatusCode: 204, Header: make(http.Header), Body: io.NopCloser(strings.NewReader(""))}, nil
			})}
			limit := maxHTTPSecrets
			if mode == "bytes" {
				limit = maxHTTPSecretBytes / 4096
			}
			if mode == "token" {
				limit = 0
			}
			for i := 0; i < limit+3; i++ {
				req, _ := http.NewRequest("POST", "https://example.com/mcp", strings.NewReader("{}"))
				resp, err := tr.RoundTrip(req)
				if i < limit {
					if err != nil {
						t.Fatal(err)
					}
					resp.Body.Close()
				} else if err != errHTTP {
					t.Fatalf("bound admitted: %v", err)
				}
			}
			if remote != limit || admissions != limit+1 || len(tr.secrets) > maxHTTPSecrets || tr.secretBytes > maxHTTPSecretBytes {
				t.Fatalf("remote=%d admissions=%d count=%d bytes=%d", remote, admissions, len(tr.secrets), tr.secretBytes)
			}
		})
	}
}

func TestHTTPResponseBoundAndCancellation(t *testing.T) {
	for _, mode := range []string{"oversize", "cancel"} {
		t.Run(mode, func(t *testing.T) {
			var attempts atomic.Int64
			entered := make(chan struct{})
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				attempts.Add(1)
				_, _ = io.Copy(io.Discard, r.Body)
				w.Header().Set("Content-Type", "text/event-stream")
				w.WriteHeader(200)
				w.(http.Flusher).Flush()
				close(entered)
				if mode == "cancel" {
					<-r.Context().Done()
					return
				}
				_, _ = io.WriteString(w, "data: "+strings.Repeat("x", maxHTTPResponseBytes))
			}))
			defer srv.Close()
			network := &http.Transport{Proxy: nil, DisableKeepAlives: true}
			defer network.CloseIdleConnections()
			lifetime, cancel := context.WithCancel(context.Background())
			defer cancel()
			tr := &credentialTransport{lifetime: lifetime, binding: CredentialBinding{Endpoint: srv.URL}, resolver: func(context.Context, CredentialBinding) (string, error) { return "token", nil }, network: network}
			done := make(chan error, 1)
			go func() {
				req, _ := http.NewRequest("POST", srv.URL, strings.NewReader("{}"))
				_, err := tr.RoundTrip(req)
				done <- err
			}()
			<-entered
			if mode == "cancel" {
				cancel()
			}
			select {
			case err := <-done:
				if err != errHTTP {
					t.Fatalf("unsafe error: %v", err)
				}
			case <-time.After(3 * time.Second):
				t.Fatal("read did not terminate")
			}
			if attempts.Load() != 1 {
				t.Fatalf("replayed: %d", attempts.Load())
			}
		})
	}
}
