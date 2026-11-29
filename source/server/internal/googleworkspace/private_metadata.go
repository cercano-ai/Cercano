package googleworkspace

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strings"
	"time"
	"unicode/utf8"

	mcphost "cercano/source/server/internal/mcp_host"
)

const privateMetadataEndpoint = "http://private.invalid/mcp"
const privateMetadataLimit = 8192 // Stricter than the receiver's 16 KiB ceiling.
var errPrivateMetadata = errors.New("Google Workspace private metadata rejected")
var privateIdentifier = regexp.MustCompile(`^[A-Za-z0-9_-]{22,128}$`)
var privateBearer = regexp.MustCompile(`^[A-Za-z0-9._~+/-]+=*$`)

// PrivateMetadataBinding is a memory-only, immutable binding for ONE child.
// Production assembly must obtain connection from the trusted manager binding,
// never request headers, status, or the attempt. generation is the owned child's
// generation. A new credential revision or identity requires a new child, not a
// retry/rebind. This seam does not admit, refresh, launch, or replay anything.
// The snapshot passed to Encode must be freshly admitted for that exact attempt.
// Concurrent Encode calls are safe; nonce uniqueness belongs to the transport.
type PrivateMetadataBinding struct {
	generation, revision, connection, clientID, subject, email string
}

// NewPrivateMetadataBinding fixes the child identity from an admitted snapshot.
// Opaque connection/revision values are NOT wire identifiers verbatim: EVERY
// value (including already wire-shaped values) is encoded as lowercase hex
// SHA256("cercano.googleworkspace.private-metadata.v1/" + kind + "\x00" + value).
// Exact UTF-8 bytes define equality (no trim, normalization, truncation or case
// folding). This is collision-resistant equality, not reversible identity or a
// secrecy guarantee. Host and receiver compare encoded values only. Domain
// separation prevents connection/revision substitution. Empty/invalid UTF-8
// identities are rejected. Nonce and generation are never hashed or synthesized.
func NewPrivateMetadataBinding(connection, generation string, admitted AccessSnapshot) (*PrivateMetadataBinding, error) {
	if connection == "" || admitted.revision == "" || !privateIdentifier.MatchString(generation) ||
		!validPrivateIdentity(admitted) {
		return nil, errPrivateMetadata
	}
	// JSON replaces invalid UTF-8; reject rather than silently changing identity.
	if !validOpaque(connection) || !validOpaque(admitted.revision) {
		return nil, errPrivateMetadata
	}
	return &PrivateMetadataBinding{generation, admitted.revision, connection, admitted.clientID, admitted.subject, admitted.email}, nil
}

func (b PrivateMetadataBinding) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "[Google Workspace private binding redacted]")
}
func (PrivateMetadataBinding) MarshalJSON() ([]byte, error) { return nil, errPrivateMetadata }
func (PrivateMetadataBinding) MarshalText() ([]byte, error) { return nil, errPrivateMetadata }
func (PrivateMetadataBinding) GobEncode() ([]byte, error)   { return nil, errPrivateMetadata }

// privateEnvelope is deliberately unexported; only Encode may serialize it.
type privateEnvelope struct {
	Version    int                `json:"version"`
	Bearer     string             `json:"bearer_sha256"`
	Body       string             `json:"body_sha256"`
	Endpoint   string             `json:"endpoint"`
	Method     string             `json:"method"`
	Target     string             `json:"target"`
	Session    *string            `json:"session"`
	Protocol   map[string]*string `json:"protocol_headers"`
	Nonce      string             `json:"nonce"`
	Generation string             `json:"generation"`
	Revision   string             `json:"credential_revision"`
	Connection string             `json:"connection"`
	ClientID   string             `json:"client_id"`
	Subject    string             `json:"subject"`
	Email      string             `json:"email"`
	Scopes     []string           `json:"granted_scopes"`
	Issued     int64              `json:"issued_at"`
	Until      int64              `json:"accept_until"`
	Expires    int64              `json:"token_expires_at"`
}

func (privateEnvelope) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "[Google Workspace private envelope redacted]")
}

// Encode provides the runtime-only admission for the exact detached transport
// attempt. It returns one canonical padded base64 header and the exact token.
// Do not log/serialize the returned mcphost value (it contains credentials).
// now is trusted host time, not request input. Deadlines are fixed, not sliding:
// floor(now), min(floor(now)+30, floor(original expiry)-30).
func (b *PrivateMetadataBinding) Encode(admitted AccessSnapshot, attempt mcphost.PrivateAttempt, now time.Time) (mcphost.PrivateAdmission, error) {
	fail := func() (mcphost.PrivateAdmission, error) { return mcphost.PrivateAdmission{}, errPrivateMetadata }
	if b == nil || b.generation != attempt.Generation || b.revision != admitted.revision ||
		b.clientID != admitted.clientID || b.subject != admitted.subject || b.email != admitted.email ||
		!validPrivateIdentity(admitted) || !privateIdentifier.MatchString(attempt.AttemptID) ||
		attempt.Endpoint != privateMetadataEndpoint || (attempt.Method != "POST" && attempt.Method != "DELETE") ||
		len(attempt.Body) > 1<<20 || !privateBearer.MatchString(admitted.access) || len(admitted.access)+7 > 8192 {
		return fail()
	}
	if !privateText(attempt.Target, 4096) || strings.ContainsAny(attempt.Target, " #") || strings.HasSuffix(attempt.Target, "?") {
		return fail()
	}
	u, err := url.ParseRequestURI(attempt.Target)
	if err != nil || u.Scheme != "" || u.Host != "" || u.EscapedPath() != "/mcp" {
		return fail()
	}
	issued, expires := now.Unix(), admitted.expiresAt.Unix()
	until := issued + 30
	if expires-30 < until {
		until = expires - 30
	}
	if issued <= 0 || expires <= 0 || issued > 253402300799 || expires > 253402300799 || until <= issued || !now.Before(time.Unix(until, 0)) {
		return fail()
	}
	if len(admitted.scopes) < 1 || len(admitted.scopes) > 128 {
		return fail()
	}
	scopes := make(map[string]bool)
	for _, s := range admitted.scopes {
		if !privateText(s, 2048) || strings.Contains(s, " ") || scopes[s] {
			return fail()
		}
		scopes[s] = true
	}
	headers := make(map[string]string)
	total := 0
	for key, values := range attempt.Headers {
		name := strings.ToLower(key)
		if !privateHeaderName(key) || len(values) != 1 {
			return fail()
		}
		if _, ok := headers[name]; ok {
			return fail()
		}
		if strings.ContainsAny(values[0], "\r\n") {
			return fail()
		}
		if name == "authorization" || name == strings.ToLower(mcphost.PrivateMetadataHeader) {
			return fail()
		}
		if name == "host" && values[0] != "private.invalid" {
			return fail()
		}
		headers[name] = values[0]
		total += len(key) + len(values[0])
	}
	optional := func(name string, limit int) (*string, bool) {
		v, ok := headers[name]
		if !ok {
			return nil, true
		}
		return &v, privateText(v, limit)
	}
	session, ok := optional("mcp-session-id", 256)
	if !ok {
		return fail()
	}
	protocol := make(map[string]*string)
	for _, name := range []string{"mcp-protocol-version", "content-type", "accept"} {
		v, ok := optional(name, 1024)
		if !ok {
			return fail()
		}
		protocol[name] = v
	}
	envelope := privateEnvelope{1, privateHash(admitted.access), privateHash(string(attempt.Body)), attempt.Endpoint, attempt.Method, attempt.Target, session, protocol, attempt.AttemptID, attempt.Generation, privateOpaque("revision", b.revision), privateOpaque("connection", b.connection), admitted.clientID, admitted.subject, admitted.email, admitted.Scopes(), issued, until, expires}
	raw, err := json.Marshal(envelope)
	if err != nil {
		return fail()
	}
	encoded := base64.StdEncoding.EncodeToString(raw)
	count := len(headers) + 2 // metadata + Authorization; Host is usually transport-synthesized.
	total += len(mcphost.PrivateMetadataHeader) + len(encoded) + len("Authorization") + 7 + len(admitted.access)
	if _, ok := headers["host"]; !ok {
		count++
		total += len("Hostprivate.invalid")
	}
	if len(encoded) > privateMetadataLimit || count > 64 || total > 32768 {
		return fail()
	}
	return mcphost.PrivateAdmission{Token: admitted.access, Headers: http.Header{mcphost.PrivateMetadataHeader: []string{encoded}}}, nil
}

func privateHash(value string) string {
	sum := sha256.Sum256([]byte(value))
	return hex.EncodeToString(sum[:])
}
func privateOpaque(kind, value string) string {
	return privateHash("cercano.googleworkspace.private-metadata.v1/" + kind + "\x00" + value)
}
func privateText(s string, limit int) bool {
	if len(s) == 0 || len(s) > limit {
		return false
	}
	for i := range s {
		if s[i] < 32 || s[i] > 126 {
			return false
		}
	}
	return true
}
func validPrivateIdentity(a AccessSnapshot) bool {
	return privateText(a.clientID, 512) && privateText(a.subject, 512) && privateText(a.email, 512) && strings.Count(a.email, "@") == 1 && !strings.HasPrefix(a.email, "@") && !strings.HasSuffix(a.email, "@")
}
func privateHeaderName(s string) bool {
	if s == "" {
		return false
	}
	for _, c := range s {
		if !((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || strings.ContainsRune("!#$%&'*+-.^_`|~", c)) {
			return false
		}
	}
	return true
}
func validOpaque(s string) bool { return s != "" && utf8.ValidString(s) }
