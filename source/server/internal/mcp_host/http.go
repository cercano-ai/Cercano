package mcphost

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"mime"
	"net"
	"net/http"
	"net/url"
	"sort"
	"strings"
	"sync"
	"time"

	"cercano/source/server/internal/agenttools"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

var errHTTP = errors.New("mcp: authenticated HTTP request failed")

// CredentialBinding is the exact configured destination and credential authority.
// References are opaque application-controlled identifiers, not account claims.
type CredentialBinding struct {
	Endpoint      string
	ConnectionID  string
	CredentialRef string
	// AttemptID is fresh per HTTP request; never reuse admission across attempts.
	AttemptID string
}

// CredentialResolver admits ONE request against binding, checking current
// identity, revisions, expiry and cancellation before releasing an access token.
// It must never return refresh credentials. No successful admission is cached.
// A disconnect fences future admissions, not requests already admitted remotely.
type CredentialResolver func(context.Context, CredentialBinding) (string, error)

// NewWithCredentialResolver enables token-only HTTP alongside unchanged stdio.
// nil deliberately fails closed for HTTP; it never falls back to ambient auth.
func NewWithCredentialResolver(reg *agenttools.Registry, dir string, wait time.Duration, resolver CredentialResolver) *Manager {
	m := New(reg, dir, wait)
	m.dialFn = func(ctx context.Context, cfg ServerConfig) (*conn, error) {
		return m.configuredDial(ctx, cfg, resolver)
	}
	return m
}

func validateEndpoint(raw string, local bool) (*url.URL, error) {
	u, err := url.Parse(raw)
	if err != nil || u == nil || u.Host == "" || u.Opaque != "" || u.User != nil || u.Fragment != "" || strings.Contains(raw, "#") || u.RawQuery != "" || u.ForceQuery {
		return nil, errors.New("mcp: invalid HTTP endpoint")
	}
	// No query is needed by this slice: rejecting all queries avoids guessing
	// which provider-specific query parameter might contain a credential.
	if u.Scheme != "https" {
		ip := net.ParseIP(u.Hostname())
		if u.Scheme != "http" || !local || ip == nil || !ip.IsLoopback() {
			return nil, errors.New("mcp: endpoint requires HTTPS (explicit literal-loopback exception only)")
		}
	}
	if strings.ContainsAny(u.Host, "\\\r\n\t") {
		return nil, errors.New("mcp: invalid HTTP endpoint")
	}
	return u, nil
}

func (m *Manager) configuredDial(ctx context.Context, cfg ServerConfig, resolver CredentialResolver) (*conn, error) {
	if err := cfg.Validate(); err != nil {
		return nil, err
	}
	if cfg.Transport != "http" {
		return m.stdioDial(ctx, cfg)
	}
	if resolver == nil {
		return nil, errors.New("mcp: HTTP credential resolver unavailable")
	}
	network := &http.Transport{
		Proxy:                 nil, // never deliver credentials through an ambient proxy
		DialContext:           (&net.Dialer{Timeout: 15 * time.Second}).DialContext,
		TLSHandshakeTimeout:   15 * time.Second,
		ResponseHeaderTimeout: 30 * time.Second,
		DisableKeepAlives:     true, // no reused-connection retry in net/http
		ForceAttemptHTTP2:     false,
	}
	rt := &credentialTransport{lifetime: ctx, binding: CredentialBinding{Endpoint: cfg.Endpoint, ConnectionID: cfg.ConnectionID, CredentialRef: cfg.CredentialRef}, resolver: resolver, network: network}
	client := &http.Client{Transport: rt, Timeout: 2 * time.Minute, CheckRedirect: func(*http.Request, []*http.Request) error { return errHTTP }}
	c, err := dial(ctx, &mcp.StreamableClientTransport{Endpoint: cfg.Endpoint, HTTPClient: client, MaxRetries: -1, DisableStandaloneSSE: true})
	if err != nil {
		network.CloseIdleConnections()
		return nil, errHTTP
	}
	c.http = true
	return c, nil
}

type credentialTransport struct {
	lifetime context.Context
	binding  CredentialBinding
	resolver CredentialResolver
	network  http.RoundTripper
	// Memory-only, per-session history: never evict a credential the peer knows.
	mu          sync.Mutex
	secrets     []string
	secretBytes int
	exhausted   bool
}

const (
	maxHTTPSecrets       = 256
	maxHTTPSecretBytes   = 64 << 10
	maxHTTPTokenBytes    = 8 << 10
	maxHTTPResponseBytes = 8 << 20
)

// On exhaustion this session permanently fails closed, before remote delivery.
// A new session requires explicit caller lifecycle action, never automatic replay.
func (t *credentialTransport) remember(token string) bool {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.exhausted {
		return false
	}
	for _, old := range t.secrets {
		if old == token {
			return true
		}
	}
	if len(token) > maxHTTPTokenBytes || len(t.secrets) >= maxHTTPSecrets || t.secretBytes+len(token) > maxHTTPSecretBytes {
		t.exhausted = true
		return false
	}
	// Own exactly the admitted bytes, not a resolver substring's larger backing allocation.
	t.secrets = append(t.secrets, strings.Clone(token))
	t.secretBytes += len(token)
	return true
}

func (t *credentialTransport) RoundTrip(req *http.Request) (*http.Response, error) {
	// Compare the entire serialized URL, including escaped path, port and host.
	// SDK stream-resume GETs are not supported; no off-endpoint or retry path.
	if req.URL.String() != t.binding.Endpoint || req.Host != req.URL.Host || (req.Method != "POST" && req.Method != "DELETE") {
		return nil, errHTTP
	}
	ctx, cancel := context.WithCancel(req.Context())
	stop := context.AfterFunc(t.lifetime, cancel)
	defer stop()
	defer cancel()
	if ctx.Err() != nil || t.lifetime.Err() != nil {
		return nil, errHTTP
	}
	t.mu.Lock()
	exhausted := t.exhausted
	t.mu.Unlock()
	if exhausted {
		return nil, errHTTP
	}
	binding := t.binding
	var attempt [16]byte
	if _, err := rand.Read(attempt[:]); err != nil {
		return nil, errHTTP
	}
	binding.AttemptID = hex.EncodeToString(attempt[:])
	token, err := t.resolver(ctx, binding)
	if err != nil || token == "" || strings.ContainsAny(token, " \r\n\t") || ctx.Err() != nil || t.lifetime.Err() != nil {
		return nil, errHTTP
	}
	if !t.remember(token) || ctx.Err() != nil || t.lifetime.Err() != nil {
		return nil, errHTTP
	}
	r := req.Clone(ctx)
	r.Header = req.Header.Clone()
	r.Header.Set("Authorization", "Bearer "+token)
	r.Header.Del("Idempotency-Key")
	r.Header.Del("X-Idempotency-Key")
	r.GetBody = nil // forbid network replay of request bodies
	resp, err := t.network.RoundTrip(r)
	if err != nil {
		return nil, errHTTP
	}
	defer resp.Body.Close()
	// Never expose provider error bodies, Location or transport errors to SDK/logs.
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return nil, errHTTP
	}
	const limit = maxHTTPResponseBytes
	body, err := io.ReadAll(io.LimitReader(resp.Body, limit+1))
	if err != nil || len(body) > limit {
		return nil, errHTTP
	}
	// Synchronize with concurrent admissions; include all secrets already delivered
	// by this session, not just the credential for this particular request.
	t.mu.Lock()
	defer t.mu.Unlock()
	tokens := append([]string(nil), t.secrets...)
	sort.Slice(tokens, func(i, j int) bool { return len(tokens[i]) > len(tokens[j]) })
	pairs := make([]string, 0, 2*len(tokens))
	for _, secret := range tokens {
		pairs = append(pairs, secret, "[redacted]")
	}
	redact := strings.NewReplacer(pairs...)
	body, err = redactHTTPResponse(body, resp.Header.Get("Content-Type"), redact)
	if err != nil || ctx.Err() != nil {
		return nil, errHTTP
	}
	headers := make(http.Header)
	for _, key := range []string{"Content-Type", "Mcp-Session-Id", "Mcp-Protocol-Version"} {
		value := resp.Header.Get(key)
		if redact.Replace(value) != value {
			return nil, errHTTP
		}
		if value != "" {
			headers.Set(key, value)
		}
	}
	return &http.Response{StatusCode: resp.StatusCode, Header: headers, Body: io.NopCloser(bytes.NewReader(body)), ContentLength: int64(len(body)), Request: req}, nil
}

// The configured endpoint is trusted to execute tools and not deliberately
// exfiltrate credentials in arbitrary encodings. This guards accidental literal
// and JSON-escaped echoes, not a malicious endpoint's covert channels.
// Decode only COMPLETE JSON messages / SSE events, never individual data lines.
func redactHTTPResponse(body []byte, contentType string, redact *strings.Replacer) ([]byte, error) {
	if len(body) == 0 {
		return body, nil
	} // accepted notification / DELETE
	media, _, err := mime.ParseMediaType(contentType)
	if err != nil {
		return nil, errHTTP
	}
	if media == "application/json" {
		return redactHTTPJSON(body, redact)
	}
	if media != "text/event-stream" {
		return nil, errHTTP
	}
	// Whole-response buffering is deliberately bounded by maxHTTPResponseBytes in
	// RoundTrip and by the request/lifetime context and HTTP client deadline. This
	// supports finite MCP response streams, not indefinite server subscriptions.
	body = bytes.TrimPrefix(body, []byte{0xef, 0xbb, 0xbf})
	normalized := strings.ReplaceAll(strings.ReplaceAll(string(body), "\r\n", "\n"), "\r", "\n")
	var out strings.Builder
	var data []string
	var fields []string
	flush := func() error {
		for _, field := range fields {
			out.WriteString(redact.Replace(field))
			out.WriteByte('\n')
		}
		if len(data) != 0 {
			clean, err := redactHTTPJSON([]byte(strings.Join(data, "\n")), redact)
			if err != nil {
				return err
			}
			out.WriteString("data: ")
			out.Write(clean)
			out.WriteByte('\n')
		}
		if len(data) != 0 || len(fields) != 0 {
			out.WriteByte('\n')
		}
		if out.Len() > maxHTTPResponseBytes {
			return errHTTP
		}
		data = nil
		fields = nil
		return nil
	}
	lines := strings.Split(normalized, "\n")
	// The final split component is not a line unless terminated by a newline.
	lines = lines[:len(lines)-1]
	for _, line := range lines {
		if line == "" {
			if err := flush(); err != nil {
				return nil, err
			}
			continue
		}
		if strings.HasPrefix(line, ":") {
			continue
		}
		field, value, _ := strings.Cut(line, ":")
		value = strings.TrimPrefix(value, " ") // SSE removes exactly one space
		if field == "data" {
			data = append(data, value)
		} else {
			fields = append(fields, line)
		}
	}
	// SSE dispatches only on a blank line, not EOF. Drop unfinished events.
	if out.Len() > maxHTTPResponseBytes {
		return nil, errHTTP
	}
	return []byte(out.String()), nil
}

func redactHTTPJSON(data []byte, redact *strings.Replacer) ([]byte, error) {
	if !json.Valid(data) {
		return nil, errHTTP
	}
	var value any
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.UseNumber()
	if decoder.Decode(&value) != nil {
		return nil, errHTTP
	}
	var scrub func(any) any
	scrub = func(v any) any {
		switch x := v.(type) {
		case string:
			return redact.Replace(x)
		case []any:
			for i := range x {
				x[i] = scrub(x[i])
			}
			return x
		case map[string]any:
			out := make(map[string]any, len(x))
			for key, v := range x {
				out[redact.Replace(key)] = scrub(v)
			}
			return out
		default:
			return v
		}
	}
	result, err := json.Marshal(scrub(value))
	if err != nil || len(result) > maxHTTPResponseBytes {
		return nil, errHTTP
	}
	return result, nil
}
