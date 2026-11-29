package mcphost

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/hex"
	"io"
	"net/http"
	"strings"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

const privateEndpoint = "http://private.invalid/mcp"
const PrivateMetadataHeader = "X-Cercano-Private-Metadata"

// PrivateAttempt is a detached snapshot of the exact outgoing HTTP attempt,
// before runtime credentials are added. The resolver must admit one immutable
// credential snapshot, not consult status separately. Body and Headers may be
// inspected or mutated without changing the request delivered to the child.
type PrivateAttempt struct {
	Generation, AttemptID, Endpoint, Method, Target string
	Headers                                         http.Header
	Body                                            []byte
}

// PrivateAdmission contains memory-only access credentials and request metadata.
// Headers may contain only one PrivateMetadataHeader value (at most 8 KiB).
// No refresh credentials, confidential client material or persistent state belong here.
type PrivateAdmission struct {
	Token   string
	Headers http.Header
}
type PrivateResolver func(context.Context, PrivateAttempt) (PrivateAdmission, error)

// OwnedPrivateConfig is a dedicated trusted-code launch API, NOT ServerConfig.
// Executable must be absolute. Args are trusted static bootstrap arguments and
// MUST NOT contain credentials. There is deliberately no endpoint, environment,
// proxy, retry, insecure-TLS or arbitrary-header option. Root must be a short,
// absolute private authority path with trusted current-user/root ancestors.
// The child owns fd3 (prebound listener), writes exactly READY\n to fd4 after
// startup, and must terminate on fd5 EOF. It must not spawn descendants or
// hand inherited descriptors to other processes. No child implementation is bundled.
type OwnedPrivateConfig struct {
	Root, Executable string
	Args             []string
	Resolver         PrivateResolver
}

type privateRequestKey struct{}
type privateRequestState struct {
	attempt PrivateAttempt
	headers http.Header
}
type privateNetwork struct{ base http.RoundTripper }

func (n privateNetwork) RoundTrip(r *http.Request) (*http.Response, error) {
	s, ok := r.Context().Value(privateRequestKey{}).(*privateRequestState)
	if !ok {
		return nil, errHTTP
	}
	c := r.Clone(r.Context())
	c.Header = r.Header.Clone()
	for k, v := range s.headers {
		c.Header[k] = append([]string(nil), v...)
	}
	return n.base.RoundTrip(c)
}

type privateTransport struct {
	credentials *credentialTransport
	generation  string
}

func newPrivateTransport(ctx context.Context, generation string, resolver PrivateResolver, network http.RoundTripper) *privateTransport {
	c := &credentialTransport{lifetime: ctx, binding: CredentialBinding{Endpoint: privateEndpoint}, network: privateNetwork{network}}
	c.resolver = func(ctx context.Context, b CredentialBinding) (string, error) {
		s, ok := ctx.Value(privateRequestKey{}).(*privateRequestState)
		if !ok {
			return "", errHTTP
		}
		a := s.attempt
		a.AttemptID = b.AttemptID
		admission, err := resolver(ctx, a)
		if err != nil || len(admission.Headers) != 1 {
			return "", errHTTP
		}
		for k, v := range admission.Headers {
			if k != http.CanonicalHeaderKey(PrivateMetadataHeader) || len(v) != 1 || v[0] == "" || len(v[0]) > maxHTTPTokenBytes || strings.ContainsAny(v[0], "\r\n") {
				return "", errHTTP
			}
			// Reuse the same bounded secret history/redaction as tokens. Metadata is
			// runtime-only too; do not let accidental child reflections escape.
			if !c.remember(v[0]) {
				return "", errHTTP
			}
		}
		s.headers = admission.Headers.Clone()
		return admission.Token, nil
	}
	return &privateTransport{c, generation}
}
func (t *privateTransport) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.URL.String() != privateEndpoint || r.Host != r.URL.Host || (r.Method != "POST" && r.Method != "DELETE") {
		return nil, errHTTP
	}
	var body []byte
	if r.Body != nil {
		defer r.Body.Close()
		var err error
		body, err = io.ReadAll(io.LimitReader(r.Body, (1<<20)+1))
		if err != nil || len(body) > 1<<20 {
			return nil, errHTTP
		}
	}
	c := r.Clone(r.Context())
	// Allow only protocol fields; arbitrary caller credential names, cookies,
	// metadata and idempotency keys (including case variants) never survive.
	c.Header = make(http.Header)
	for k, v := range r.Header {
		canonical := http.CanonicalHeaderKey(k)
		switch canonical {
		case "Content-Type", "Accept", "Mcp-Session-Id", "Mcp-Protocol-Version":
			if _, exists := c.Header[canonical]; exists || len(v) != 1 {
				return nil, errHTTP
			}
			c.Header[canonical] = append([]string(nil), v...)
		}
	}
	// Trailers are another caller-controlled header channel, not admitted protocol
	// fields. Do not preserve them or caller-selected transfer framing.
	c.Trailer = nil
	c.TransferEncoding = nil
	c.GetBody = nil
	c.Body = io.NopCloser(bytes.NewReader(body))
	c.ContentLength = int64(len(body))
	s := &privateRequestState{attempt: PrivateAttempt{Generation: t.generation, Endpoint: privateEndpoint, Method: c.Method, Target: c.URL.RequestURI(), Headers: c.Header.Clone(), Body: bytes.Clone(body)}}
	c = c.WithContext(context.WithValue(c.Context(), privateRequestKey{}, s))
	return t.credentials.RoundTrip(c)
}
func privateGeneration() (string, error) {
	var b [16]byte
	if _, err := rand.Read(b[:]); err != nil {
		return "", errHTTP
	}
	return hex.EncodeToString(b[:]), nil
}

// Transport returns the bounded SDK transport for this one child generation.
// Closing the owner or canceling its launch context permanently fences requests;
// callers must never replay mutations or automatically restart a generation.
func (p *OwnedPrivateHTTP) Transport() *mcp.StreamableClientTransport {
	return &mcp.StreamableClientTransport{Endpoint: privateEndpoint, HTTPClient: p.client, MaxRetries: -1, DisableStandaloneSSE: true}
}
