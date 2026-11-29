package mcphost

import (
	"context"
	"errors"
	"io"
	"net/http"
	"strings"
	"sync/atomic"
	"testing"
)

func TestPrivateAttemptBoundary(t *testing.T) {
	var sent atomic.Int64
	resolver := func(_ context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		if string(a.Body) != "exact-body" || a.Headers.Get("Mcp-Session-Id") != "session" || a.Headers.Get("Mcp-Protocol-Version") != "version" || a.Method != "POST" || a.Target != "/mcp" || a.Generation != "generation" {
			t.Error("incorrect binding")
		}
		return PrivateAdmission{Token: "secret-token", Headers: http.Header{PrivateMetadataHeader: []string{"secret-metadata"}}}, nil
	}
	network := roundTripFunc(func(r *http.Request) (*http.Response, error) {
		sent.Add(1)
		b, _ := io.ReadAll(r.Body)
		if string(b) != "exact-body" || r.GetBody != nil || r.Header.Get("Idempotency-Key") != "" || r.Header.Get("Authorization") != "Bearer secret-token" || r.Header.Get(PrivateMetadataHeader) != "secret-metadata" {
			t.Error("wire changed")
		}
		return &http.Response{StatusCode: 200, Header: http.Header{"Content-Type": []string{"application/json"}, "Location": []string{"secret-token"}}, Body: io.NopCloser(strings.NewReader(`{"value":"secret-token secret-metadata"}`))}, nil
	})
	tr := newPrivateTransport(context.Background(), "generation", resolver, network)
	r, _ := http.NewRequest("POST", privateEndpoint, strings.NewReader("exact-body"))
	r.Header.Set("Mcp-Session-Id", "session")
	r.Header.Set("Mcp-Protocol-Version", "version")
	r.Header.Set("Idempotency-Key", "no-replay")
	resp, err := tr.RoundTrip(r)
	if err != nil {
		t.Fatal(err)
	}
	b, _ := io.ReadAll(resp.Body)
	resp.Body.Close()
	if strings.Contains(string(b), "secret-") || resp.Header.Get("Location") != "" {
		t.Fatal("runtime admission reflected")
	}
	for _, url := range []string{"http://other.invalid/mcp", privateEndpoint + "?query=1", privateEndpoint + "/other"} {
		r, _ = http.NewRequest("POST", url, nil)
		if _, err = tr.RoundTrip(r); err != errHTTP {
			t.Fatal("endpoint substitution")
		}
	}
	r, _ = http.NewRequest("GET", privateEndpoint, nil)
	if _, err = tr.RoundTrip(r); err != errHTTP {
		t.Fatal("SSE accepted")
	}
	r, _ = http.NewRequest("POST", privateEndpoint, strings.NewReader(strings.Repeat("x", (1<<20)+1)))
	if _, err = tr.RoundTrip(r); err != errHTTP {
		t.Fatal("oversize accepted")
	}
	if sent.Load() != 1 {
		t.Fatal("unexpected network request")
	}
}

func TestPrivateAdmissionFailures(t *testing.T) {
	for _, headers := range []http.Header{nil, {"Authorization": []string{"bad"}}, {PrivateMetadataHeader: []string{"a", "b"}}, {PrivateMetadataHeader: []string{"a\r\nb"}}, {PrivateMetadataHeader: []string{strings.Repeat("a", maxHTTPTokenBytes+1)}}} {
		tr := newPrivateTransport(context.Background(), "generation", func(context.Context, PrivateAttempt) (PrivateAdmission, error) {
			return PrivateAdmission{Token: "secret-token", Headers: headers}, nil
		}, roundTripFunc(func(*http.Request) (*http.Response, error) {
			t.Error("invalid admission delivered")
			return nil, errors.New("raw secret-token")
		}))
		r, _ := http.NewRequest("POST", privateEndpoint, nil)
		if _, err := tr.RoundTrip(r); err != errHTTP {
			t.Fatal("unsafe admission accepted")
		}
	}
}

func TestPrivateHeaderAllowlist(t *testing.T) {
	for _, duplicate := range []bool{false, true} {
		calls := 0
		tr := newPrivateTransport(context.Background(), "g", func(_ context.Context, a PrivateAttempt) (PrivateAdmission, error) {
			calls++
			if len(a.Headers) != 1 || a.Headers.Get("Mcp-Session-Id") != "session" {
				t.Fatal(a.Headers)
			}
			a.Headers.Set("Mcp-Session-Id", "mutated")
			a.Body[0] = 'X'
			return PrivateAdmission{Token: "secret-token", Headers: http.Header{PrivateMetadataHeader: []string{"metadata"}}}, nil
		}, roundTripFunc(func(r *http.Request) (*http.Response, error) {
			b, _ := io.ReadAll(r.Body)
			if len(r.Trailer) != 0 || len(r.TransferEncoding) != 0 || len(r.Header) != 3 || r.Header.Get("Mcp-Session-Id") != "session" || string(b) != "body" || r.GetBody != nil {
				t.Fatal("snapshot or allowlist violation", r.Header)
			}
			return &http.Response{StatusCode: 200, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(""))}, nil
		}))
		r, _ := http.NewRequest("POST", privateEndpoint, strings.NewReader("body"))
		r.Header = http.Header{"mcp-session-id": []string{"session"}, "Authorization": []string{"caller"}, "authorization": []string{"caller2"}, "X-Api-Key": []string{"credential"}, "Cookie": []string{"credential"}, "IDEMPOTENCY-KEY": []string{"replay"}, "x-idempotency-key": []string{"replay"}, "X-CERCANO-PRIVATE-METADATA": []string{"caller"}}
		r.Trailer = http.Header{"X-Api-Key": []string{"credential"}}
		r.TransferEncoding = []string{"chunked"}
		if duplicate {
			r.Header["Mcp-Session-Id"] = []string{"other"}
		}
		resp, err := tr.RoundTrip(r)
		if duplicate {
			if err == nil || calls != 0 {
				t.Fatal("duplicate admitted")
			}
		} else {
			if err != nil {
				t.Fatal(err)
			}
			resp.Body.Close()
			if calls != 1 {
				t.Fatal(calls)
			}
		}
	}
}
