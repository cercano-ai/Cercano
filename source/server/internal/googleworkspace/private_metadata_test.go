package googleworkspace

import (
	"bytes"
	"encoding/base64"
	"encoding/gob"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	mcphost "cercano/source/server/internal/mcp_host"
)

// All credentials/identities in this file are deliberately SYNTHETIC.
func metadataFixture(t *testing.T) (*PrivateMetadataBinding, AccessSnapshot, mcphost.PrivateAttempt, time.Time) {
	t.Helper()
	now := time.Unix(1800000000, 750000000)
	snapshot := AccessSnapshot{access: "SYNTHETIC.token+only/==", subject: "synthetic-subject", email: "synthetic@example.invalid", clientID: "synthetic-client", revision: "rev:1/simple", expiresAt: now.Add(120 * time.Second), scopes: []string{"scope:synthetic"}}
	attempt := mcphost.PrivateAttempt{Generation: strings.Repeat("a", 32), AttemptID: strings.Repeat("b", 32), Endpoint: privateMetadataEndpoint, Method: "POST", Target: "/mcp?q=%2F", Headers: http.Header{"Content-Type": []string{"application/json"}, "Accept": []string{"application/json, text/event-stream"}}, Body: []byte("{\"synthetic\":true}\n")}
	b, err := NewPrivateMetadataBinding("personal", attempt.Generation, snapshot)
	if err != nil {
		t.Fatal("fixture binding rejected")
	}
	return b, snapshot, attempt, now
}
func decodeMetadata(t *testing.T, a mcphost.PrivateAdmission) map[string]any {
	t.Helper()
	if len(a.Headers) != 1 {
		t.Fatal("wrong header cardinality")
	}
	encoded := a.Headers.Get(mcphost.PrivateMetadataHeader)
	raw, err := base64.StdEncoding.DecodeString(encoded)
	if err != nil || base64.StdEncoding.EncodeToString(raw) != encoded {
		t.Fatal("noncanonical base64")
	}
	var m map[string]any
	if json.Unmarshal(raw, &m) != nil {
		t.Fatal("invalid JSON")
	}
	return m
}
func TestPrivateMetadataExact(t *testing.T) {
	b, s, a, now := metadataFixture(t)
	result, err := b.Encode(s, a, now)
	if err != nil {
		t.Fatal("encode failed")
	}
	m := decodeMetadata(t, result)
	if len(m) != 19 || result.Token != s.access || m["bearer_sha256"] != privateHash(s.access) || m["body_sha256"] != privateHash(string(a.Body)) || m["nonce"] != a.AttemptID || m["generation"] != a.Generation {
		t.Fatal("incorrect exact-attempt binding")
	}
	if m["issued_at"] != float64(now.Unix()) || m["accept_until"] != float64(now.Unix()+30) || m["token_expires_at"] != float64(s.expiresAt.Unix()) {
		t.Fatal("incorrect timestamps")
	}
	if m["session"] != nil {
		t.Fatal("absent session not null")
	}
	p := m["protocol_headers"].(map[string]any)
	if len(p) != 3 || p["mcp-protocol-version"] != nil || p["accept"] != a.Headers.Get("Accept") {
		t.Fatal("protocol not exact")
	}
	a.Headers["Mcp-Session-Id"] = []string{" exact session "}
	a.Headers["Mcp-Protocol-Version"] = []string{"2025-03-26"}
	result, err = b.Encode(s, a, now)
	if err != nil || decodeMetadata(t, result)["session"] != " exact session " {
		t.Fatal("session changed")
	}
	s.expiresAt = time.Unix(now.Unix()+45, 999999999)
	result, err = b.Encode(s, a, now)
	if err != nil || decodeMetadata(t, result)["accept_until"] != float64(now.Unix()+15) {
		t.Fatal("expiry margin not conservative")
	}
	a.Method = "DELETE"
	a.Body = nil
	if _, err = b.Encode(s, a, now); err != nil {
		t.Fatal("DELETE rejected")
	}
}
func TestPrivateMetadataRejects(t *testing.T) {
	cases := map[string]func(*AccessSnapshot, *mcphost.PrivateAttempt, *time.Time){
		"refresh revision": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.revision += "new" },
		"subject":          func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.subject += "new" },
		"client":           func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.clientID += "new" },
		"email":            func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.email = "other@example.invalid" },
		"generation": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Generation = strings.Repeat("z", 32)
		},
		"nonce": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.AttemptID = "short" },
		"GET":   func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Method = "GET" },
		"endpoint": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Endpoint = "https://example.invalid/mcp"
		},
		"target":      func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Target = "/other" },
		"empty query": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Target = "/mcp?" },
		"token":       func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.access = "bad token" },
		"long token": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			s.access = strings.Repeat("a", 8192-6)
		},
		"expiry": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			s.expiresAt = n.Add(30 * time.Second)
		},
		"zero time": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { *n = time.Unix(0, 0) },
		"future max": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			s.expiresAt = time.Unix(253402300800, 0)
		},
		"empty scopes": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.scopes = nil },
		"duplicate scope": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			s.scopes = append(s.scopes, s.scopes[0])
		},
		"bad scope": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { s.scopes = []string{"bad scope"} },
		"oversize metadata": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			s.scopes = []string{strings.Repeat("a", 2048), strings.Repeat("b", 2048), strings.Repeat("c", 2048)}
		},
		"duplicate": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Headers["accept"] = []string{"x"} },
		"unknown duplicate": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Headers["X-Unknown"] = []string{"a", "b"}
		},
		"empty slice":    func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Headers["X-Unknown"] = nil },
		"empty protocol": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Headers["Accept"] = []string{""} },
		"empty session": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Headers["Mcp-Session-Id"] = []string{""}
		},
		"injection": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Headers["X-Unknown"] = []string{"a\r\nb"}
		},
		"authorization": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Headers["Authorization"] = []string{"Bearer other"}
		},
		"body size": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) { a.Body = make([]byte, (1<<20)+1) },
		"header size": func(s *AccessSnapshot, a *mcphost.PrivateAttempt, n *time.Time) {
			a.Headers["X-Unknown"] = []string{strings.Repeat("a", 32768)}
		},
	}
	for name, change := range cases {
		t.Run(name, func(t *testing.T) {
			b, s, a, n := metadataFixture(t)
			change(&s, &a, &n)
			result, err := b.Encode(s, a, n)
			if err == nil || result.Token != "" || len(result.Headers) != 0 {
				t.Fatal("expected empty generic rejection")
			}
			if err.Error() != "Google Workspace private metadata rejected" {
				t.Fatal("error leaks details")
			}
		})
	}
}
func TestPrivateMetadataIdentityAndGuards(t *testing.T) {
	b, s, a, n := metadataFixture(t)
	for _, v := range []string{"", "\xff"} {
		if _, err := NewPrivateMetadataBinding(v, a.Generation, s); err == nil {
			t.Fatal("invalid connection accepted")
		}
	}
	s.revision = "\xff"
	if _, err := NewPrivateMetadataBinding("personal", a.Generation, s); err == nil {
		t.Fatal("invalid revision accepted")
	}
	if privateOpaque("connection", "personal") == privateOpaque("revision", "personal") || privateOpaque("connection", "personal") == privateOpaque("connection", "Personal") {
		t.Fatal("identity domain/equality loss")
	}
	for _, v := range []any{b, *b, privateEnvelope{Bearer: "SYNTHETIC-SENTINEL"}} {
		for _, format := range []string{"%v", "%+v", "%#v", "%s", "%d", "%f"} {
			rendered := fmt.Sprintf(format, v)
			if strings.Contains(rendered, "SYNTHETIC") || strings.Contains(rendered, "personal") || !strings.Contains(rendered, "redacted") {
				t.Fatal("format leak")
			}
		}
	}
	if _, err := json.Marshal(b); err == nil {
		t.Fatal("binding JSON allowed")
	}
	if _, err := b.MarshalText(); err == nil {
		t.Fatal("binding text allowed")
	}
	var out bytes.Buffer
	if gob.NewEncoder(&out).Encode(b) == nil {
		t.Fatal("binding gob allowed")
	}
	var nilBinding *PrivateMetadataBinding
	if _, err := nilBinding.Encode(s, a, n); err == nil {
		t.Fatal("nil binding allowed")
	}
}

// Opt-in, real receiver interoperability with no live runtime or Google access:
// Requires Python 3.11+ (the receiver uses asyncio.timeout).
// CERCANO_PRIVATE_METADATA_PYTHON=/absolute/path/to/python3 go test ./internal/googleworkspace -run TestPrivateMetadataPython
func TestPrivateMetadataPython(t *testing.T) {
	python := os.Getenv("CERCANO_PRIVATE_METADATA_PYTHON")
	if python == "" {
		t.Skip("offline Python receiver opt-in")
	}
	if !filepath.IsAbs(python) {
		t.Fatal("Python path must be absolute")
	}
	b, s, a, n := metadataFixture(t)
	result, err := b.Encode(s, a, n)
	if err != nil {
		t.Fatal("encode failed")
	}
	module, err := filepath.Abs("../../integrations/google_workspace")
	if err != nil {
		t.Fatal("receiver path")
	}
	payload := map[string]any{"metadata": result.Headers.Get(mcphost.PrivateMetadataHeader), "token": result.Token, "body": base64.StdEncoding.EncodeToString(a.Body), "now": n.Unix(), "generation": a.Generation, "nonce": a.AttemptID}
	raw, _ := json.Marshal(payload)
	const script = `
import sys
# No network, process launch or audited writes in this offline subprocess.
def audit(event, args):
    if event in ('socket.connect','socket.bind','socket.getaddrinfo','subprocess.Popen','os.system','os.posix_spawn'):
        raise RuntimeError('offline test denied operation')
    if event == 'open' and (isinstance(args[1], str) and any(c in args[1] for c in 'wax+') or isinstance(args[2], int) and args[2] & 0x603):
        raise RuntimeError('offline test denied write')
sys.addaudithook(audit)
import asyncio, base64, hashlib, json
sys.path.insert(0, sys.argv[1])
import private_admission as p
v=json.load(sys.stdin)
m=json.loads(base64.b64decode(v['metadata'],validate=True))
assert base64.b64encode(base64.b64decode(v['metadata'])).decode()==v['metadata']
def opaque(kind,value):
    return hashlib.sha256(('cercano.googleworkspace.private-metadata.v1/'+kind+'\0'+value).encode()).hexdigest()
assert m['connection']==opaque('connection','personal')
assert m['credential_revision']==opaque('revision','rev:1/simple')
assert m['generation']==v['generation'] and m['nonce']==v['nonce']
body=base64.b64decode(v['body'])
assert m['bearer_sha256']==hashlib.sha256(v['token'].encode('ascii')).hexdigest()
assert m['body_sha256']==hashlib.sha256(body).hexdigest()
owner=p._Owner(frozenset({'scope:synthetic'}),wall=lambda:v['now']+.75,mono=lambda:0)
async def app(scope,receive,send):
    assert p._credential_token()==v['token']
    assert p.current_admission().connection==m['connection']
    assert not any(k in (b'authorization',b'x-cercano-private-metadata') for k,_ in scope['headers'])
    assert (await receive())['body']==body
    await send({'type':'http.response.start','status':204})
async def run():
    middleware=p.PrivateAdmissionMiddleware(app,_owner=owner)
    headers=[(b'host',b'private.invalid'),(b'authorization',('Bearer '+v['token']).encode()),(b'x-cercano-private-metadata',v['metadata'].encode()),(b'content-type',b'application/json'),(b'accept',b'application/json, text/event-stream')]
    scope={'type':'http','scheme':'http','method':'POST','raw_path':b'/mcp','query_string':b'q=%2F','headers':headers}
    async def request(data):
        sent=[]
        async def receive(): return {'type':'http.request','body':data,'more_body':False}
        async def send(message): sent.append(message)
        await middleware(scope,receive,send)
        return sent[0]['status']
    assert await request(body+b'tamper')==403
    assert await request(body)==204
    assert await request(body)==403
    try: p._credential_token()
    except p.AdmissionDenied: pass
    else: raise AssertionError('credential context survived')
asyncio.run(run())
print('offline receiver accepted; tamper and replay rejected')
`
	cmd := exec.Command(python, "-I", "-B", "-c", script, module)
	cmd.Stdin = bytes.NewReader(raw)
	// Never surface subprocess output: an assertion/child could reflect credentials.
	if err := cmd.Run(); err != nil {
		t.Fatal("offline receiver interoperability failed (output suppressed)")
	}
}
