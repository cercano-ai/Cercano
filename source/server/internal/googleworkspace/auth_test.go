package googleworkspace

import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/secrets"

	"github.com/99designs/keyring"
)

type transport func(*http.Request) (*http.Response, error)

func (f transport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }
func response(status int, body string) *http.Response {
	return &http.Response{StatusCode: status, Body: io.NopCloser(strings.NewReader(body)), Header: make(http.Header)}
}
func manager(t *testing.T, store secrets.Store, f transport) *Manager {
	t.Helper()
	m, err := NewManager(store, "test", Config{ClientID: "configured-test-client", Scopes: []string{"scope-a", "scope-b"}, Client: &http.Client{Transport: transport(func(r *http.Request) (*http.Response, error) {
		if r.URL.String() == identityURL {
			return response(200, `{"sub":"test-subject","email":"test@example.test","email_verified":true}`), nil
		}
		return f(r)
	})}})
	if err != nil {
		t.Fatal(err)
	}
	return m
}
func seed(t *testing.T, m *Manager, expired bool) {
	t.Helper()
	exp := time.Now().Add(time.Hour)
	if expired {
		exp = time.Now().Add(-time.Hour)
	}
	if err := m.save(credential{Subject: "test-subject", Email: "test@example.test", ClientID: m.config.ClientID, Access: "old-access", Refresh: "private-refresh", ExpiresAt: exp, Scopes: m.config.Scopes}); err != nil {
		t.Fatal(err)
	}
}
func TestConfiguration(t *testing.T) {
	for _, c := range []Config{{}, {ClientID: "id"}, {Scopes: []string{"s"}}, {ClientID: "id", Scopes: []string{""}}, {ClientID: "id", Scopes: []string{"s s"}}, {ClientID: "id", Scopes: []string{"s", "s"}}} {
		if _, err := NewManager(secrets.NewMemory(), "p", c); err == nil {
			t.Fatal("accepted incomplete configuration")
		}
	}
}
func TestLifecycle(t *testing.T) {
	var calls atomic.Int32
	m := manager(t, secrets.NewMemory(), func(r *http.Request) (*http.Response, error) {
		calls.Add(1)
		_ = r.ParseForm()
		if r.URL.String() == revokeURL {
			if r.Form.Get("token") != "rotated-refresh" {
				t.Error("wrong revocation credential")
			}
			return response(200, ""), nil
		}
		if r.Form.Get("refresh_token") != "private-refresh" || r.Form.Get("grant_type") != "refresh_token" || r.Form.Get("client_id") != "configured-test-client" {
			t.Error("wrong refresh form")
		}
		return response(200, `{"access_token":"new-access","refresh_token":"rotated-refresh","token_type":"Bearer","expires_in":3600}`), nil
	})
	if st, err := m.Status(); err != nil || st.Connected {
		t.Fatal(st, err)
	}
	if _, err := m.Token(context.Background()); !errors.Is(err, ErrLoginRequired) {
		t.Fatal(err)
	}
	seed(t, m, false)
	if tok, err := m.Token(context.Background()); tok != "old-access" || err != nil || calls.Load() != 0 {
		t.Fatal("fresh token path", err)
	}
	seed(t, m, true)
	if st, err := m.Status(); err != nil || !st.NeedsRefresh {
		t.Fatal(st, err)
	}
	var wg sync.WaitGroup
	for range 12 {
		wg.Add(1)
		go func() {
			defer wg.Done()
			tok, err := m.Token(context.Background())
			if err != nil || tok != "new-access" {
				t.Error("refresh", err)
			}
		}()
	}
	wg.Wait()
	if calls.Load() != 1 {
		t.Fatal("refresh not single flight", calls.Load())
	}
	c, err := m.load()
	if err != nil || c.Refresh != "rotated-refresh" {
		t.Fatal("rotation not persisted", err)
	}
	if err = m.Disconnect(context.Background()); err != nil {
		t.Fatal(err)
	}
	if st, err := m.Status(); err != nil || st.Connected {
		t.Fatal(st, err)
	}
	if err = m.Disconnect(context.Background()); err != nil || calls.Load() != 2 {
		t.Fatal("disconnect idempotence", err)
	}
}
func TestRefreshErrorsAndScopes(t *testing.T) {
	tests := []struct {
		name, body string
		status     int
		want       error
	}{
		{"invalid grant", `{"error":"invalid_grant","error_description":"private-refresh"}`, 400, ErrLoginRequired},
		{"server", `{"error":"private-refresh"}`, 500, ErrOAuth},
		{"malformed", `private-refresh`, 200, ErrOAuth},
		{"empty token", `{"token_type":"Bearer","expires_in":3600}`, 200, ErrOAuth},
		{"type", `{"access_token":"a","token_type":"MAC","expires_in":3600}`, 200, ErrOAuth},
		{"expiry", `{"access_token":"a","token_type":"Bearer","expires_in":0}`, 200, ErrOAuth},
		{"partial scope", `{"access_token":"a","token_type":"Bearer","expires_in":3600,"scope":"scope-a"}`, 200, ErrScopes},
		{"empty scope", `{"access_token":"a","token_type":"Bearer","expires_in":3600,"scope":""}`, 200, ErrScopes},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) { return response(tt.status, tt.body), nil })
			seed(t, m, true)
			if tok, err := m.Token(context.Background()); tok != "" || !errors.Is(err, tt.want) || strings.Contains(err.Error(), "private-refresh") {
				t.Fatal("unsafe/unexpected error", err)
			}
			c, _ := m.load()
			if c.Access != "old-access" {
				t.Fatal("failed response persisted")
			}
		})
	}
	t.Run("preserve refresh and scopes", func(t *testing.T) {
		m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) {
			return response(200, `{"access_token":"a","token_type":"Bearer","expires_in":3600,"scope":"scope-b scope-a extra"}`), nil
		})
		seed(t, m, true)
		if _, err := m.Token(context.Background()); err != nil {
			t.Fatal(err)
		}
		c, _ := m.load()
		if c.Refresh != "private-refresh" || len(c.Scopes) != 3 {
			t.Fatal("omitted refresh not preserved")
		}
	})
}

type brokenStore struct {
	secrets.Store
	setFail, deleteFail bool
}

func (b brokenStore) Set(k, v string) error {
	if b.setFail {
		return errors.New("secret backend detail")
	}
	return b.Store.Set(k, v)
}
func (b brokenStore) Delete(k string) error {
	if b.deleteFail {
		return errors.New("secret backend detail")
	}
	return b.Store.Delete(k)
}
func TestStorageAndGuards(t *testing.T) {
	noHTTP := func(*http.Request) (*http.Response, error) {
		t.Error("unexpected HTTP")
		return nil, errors.New("unexpected")
	}
	t.Run("read only", func(t *testing.T) {
		store := secrets.NewMemory()
		m := manager(t, store, noHTTP)
		seed(t, m, true)
		m.store = secrets.Guard(store, secrets.Options{ReadOnly: true})
		if _, err := m.Token(context.Background()); !errors.Is(err, secrets.ErrReadOnly) {
			t.Fatal(err)
		}
		if err := m.Login(context.Background(), func(string) error { t.Fatal("opened browser"); return nil }); !errors.Is(err, secrets.ErrReadOnly) {
			t.Fatal(err)
		}
		if err := m.Disconnect(context.Background()); !errors.Is(err, secrets.ErrReadOnly) {
			t.Fatal(err)
		}
	})
	t.Run("disabled", func(t *testing.T) {
		m := manager(t, secrets.NewMemory(), noHTTP)
		t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
		if _, err := m.Token(context.Background()); err == nil {
			t.Fatal("disabled access permitted")
		}
		if _, err := m.Status(); err == nil {
			t.Fatal("disabled status permitted")
		}
	})
	t.Run("persist before return", func(t *testing.T) {
		m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) {
			return response(200, `{"access_token":"a","token_type":"Bearer","expires_in":3600}`), nil
		})
		seed(t, m, true)
		m.store = brokenStore{Store: m.store, setFail: true}
		if tok, err := m.Token(context.Background()); tok != "" || !errors.Is(err, ErrCredential) {
			t.Fatal(err)
		}
	})
	for _, raw := range []string{"malformed", `{"client_id":"other"}`} {
		m := manager(t, secrets.NewMemory(), noHTTP)
		_ = m.store.Set(m.key, raw)
		if _, err := m.Token(context.Background()); !errors.Is(err, ErrCredential) {
			t.Fatal(err)
		}
	}
	t.Run("scope config grows", func(t *testing.T) {
		m := manager(t, secrets.NewMemory(), noHTTP)
		seed(t, m, false)
		m.config.Scopes = append(m.config.Scopes, "new")
		if _, err := m.Token(context.Background()); !errors.Is(err, ErrScopes) {
			t.Fatal(err)
		}
	})
}

// Match keyringStore: Get normalizes absence, but Delete returns the native error.
type absentKeychainStore struct {
	secrets.Store
	deletes int
}

func (s *absentKeychainStore) Delete(string) error {
	s.deletes++
	return keyring.ErrKeyNotFound
}

func TestDisconnectAbsentKeychain(t *testing.T) {
	store := &absentKeychainStore{Store: secrets.NewMemory()}
	m := manager(t, store, func(*http.Request) (*http.Response, error) {
		t.Fatal("unexpected revocation for absent credential")
		return nil, errors.New("unexpected HTTP")
	})
	for range 2 {
		if err := m.Disconnect(context.Background()); err != nil {
			t.Fatalf("disconnect absent credential: %v", err)
		}
	}
	if store.deletes != 0 {
		t.Fatalf("deleted known-absent credential %d times", store.deletes)
	}
}

type unreadableStore struct{ brokenStore }

func (unreadableStore) Get(string) (string, error) {
	return "", errors.New("secret backend read detail")
}

func TestDisconnectReadFailure(t *testing.T) {
	for _, deletionFails := range []bool{false, true} {
		store := secrets.NewMemory()
		m := manager(t, store, func(*http.Request) (*http.Response, error) {
			t.Fatal("unexpected revocation for unreadable credential")
			return nil, errors.New("unexpected HTTP")
		})
		seed(t, m, false)
		m.store = unreadableStore{brokenStore{Store: store, deleteFail: deletionFails}}
		err := m.Disconnect(context.Background())
		if !errors.Is(err, ErrRevocation) || errors.Is(err, ErrCredential) != deletionFails {
			t.Fatalf("read failure behavior changed: %v", err)
		}
		if strings.Contains(err.Error(), "secret backend") {
			t.Fatal("backend error exposed", err)
		}
		_, readErr := store.Get(m.key)
		if (readErr == nil) != deletionFails {
			t.Fatal("local deletion not attempted after read failure")
		}
	}
}

func TestDisconnectFailures(t *testing.T) {
	for _, deletionFails := range []bool{false, true} {
		m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) { return response(503, "private-refresh"), nil })
		seed(t, m, false)
		m.store = brokenStore{Store: m.store, deleteFail: deletionFails}
		err := m.Disconnect(context.Background())
		if !errors.Is(err, ErrRevocation) || strings.Contains(err.Error(), "private-refresh") {
			t.Fatal(err)
		}
		if errors.Is(err, ErrCredential) != deletionFails {
			t.Fatal("deletion failure hidden", err)
		}
		if !deletionFails {
			if st, _ := m.Status(); st.Connected {
				t.Fatal("local credential retained")
			}
		}
	}
}
func TestCallbackSecurity(t *testing.T) {
	done := make(chan callback, 1)
	h := callbackHandler("127.0.0.1:1234", "expected", done)
	for _, tc := range []struct{ method, host, query, origin string }{
		{"GET", "127.0.0.1:1234", "state=wrong&code=a", ""},
		{"GET", "127.0.0.1:1234", "state=wrong&error=denied", ""},
		{"GET", "127.0.0.1:1234", "state=expected&state=expected&code=a", ""},
		{"GET", "127.0.0.1:1234", "state=expected&code=a&code=b", ""},
		{"GET", "127.0.0.1:1234", "state=expected&code=a&error=bad", ""},
		{"POST", "127.0.0.1:1234", "state=expected&code=a", ""},
		{"GET", "attacker", "state=expected&code=a", ""},
		{"GET", "127.0.0.1:1234", "state=expected&code=a", "https://attacker"},
		{"GET", "127.0.0.1:1234", "state=expected&code=%zz", ""},
	} {
		r := httptest.NewRequest(tc.method, "http://"+tc.host+"/google/callback?"+tc.query, nil)
		r.Header.Set("Origin", tc.origin)
		w := httptest.NewRecorder()
		h.ServeHTTP(w, r)
		if w.Code != 400 || len(done) != 0 {
			t.Fatal("invalid callback consumed attempt", w.Code)
		}
	}
	for i, want := range []int{200, 409} {
		r := httptest.NewRequest("GET", "http://127.0.0.1:1234/google/callback?state=expected&code=approved", nil)
		w := httptest.NewRecorder()
		h.ServeHTTP(w, r)
		if w.Code != want {
			t.Fatal(i, w.Code)
		}
	}
	if len(done) != 1 {
		t.Fatal("callback replay")
	}
}
func TestBrowserLogin(t *testing.T) {
	var challenge, redirect string
	m := manager(t, secrets.NewMemory(), func(r *http.Request) (*http.Response, error) {
		_ = r.ParseForm()
		sum := sha256.Sum256([]byte(r.Form.Get("code_verifier")))
		if base64.RawURLEncoding.EncodeToString(sum[:]) != challenge || r.Form.Get("redirect_uri") != redirect || r.Form.Get("code") != "one-use" {
			t.Error("PKCE/redirect exchange mismatch")
		}
		return response(200, `{"access_token":"a","refresh_token":"r","token_type":"Bearer","expires_in":3600,"scope":"scope-a scope-b"}`), nil
	})
	err := m.Login(context.Background(), func(target string) error {
		u, _ := url.Parse(target)
		q := u.Query()
		challenge = q.Get("code_challenge")
		redirect = q.Get("redirect_uri")
		if u.Scheme != "https" || u.Host != "accounts.google.com" || q.Get("state") == "" || q.Get("code_challenge_method") != "S256" || q.Get("access_type") != "offline" || q.Get("prompt") != "consent" || q.Get("scope") != "scope-a scope-b" {
			t.Error("unsafe authorize parameters")
		}
		// Only local loopback HTTP: no Google or other external connection occurs.
		res, err := http.Get(redirect + "?" + url.Values{"state": {q.Get("state")}, "code": {"one-use"}}.Encode())
		if err == nil {
			res.Body.Close()
		}
		return err
	})
	if err != nil {
		t.Fatal(err)
	}
	if st, err := m.Status(); err != nil || !st.Connected {
		t.Fatal(st, err)
	}
}
func TestLoginFailures(t *testing.T) {
	for _, mode := range []string{"opener", "cancel", "denied", "missing-refresh", "missing-scopes", "save"} {
		t.Run(mode, func(t *testing.T) {
			var revoked bool
			m := manager(t, secrets.NewMemory(), func(r *http.Request) (*http.Response, error) {
				if r.URL.String() == revokeURL {
					revoked = true
					return response(200, ""), nil
				}
				body := map[string]any{"access_token": "a", "refresh_token": "r", "token_type": "Bearer", "expires_in": 3600, "scope": "scope-a scope-b"}
				if mode == "missing-refresh" {
					delete(body, "refresh_token")
				}
				if mode == "missing-scopes" {
					delete(body, "scope")
				}
				b, _ := json.Marshal(body)
				return response(200, string(b)), nil
			})
			if mode == "save" {
				m.store = brokenStore{Store: m.store, setFail: true}
			}
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			err := m.Login(ctx, func(target string) error {
				if mode == "opener" {
					return errors.New("untrusted detail")
				}
				if mode == "cancel" {
					cancel()
					return nil
				}
				u, _ := url.Parse(target)
				q := u.Query()
				v := url.Values{"state": {q.Get("state")}, "code": {"c"}}
				if mode == "denied" {
					v.Del("code")
					v.Set("error", "access_denied")
				}
				res, e := http.Get(q.Get("redirect_uri") + "?" + v.Encode())
				if e == nil {
					res.Body.Close()
				}
				return e
			})
			if err == nil {
				t.Fatal("login should fail")
			}
			if (mode == "save" || mode == "missing-refresh" || mode == "missing-scopes") && !revoked {
				t.Fatal("unpersisted grant not revoked")
			}
			if st, _ := m.Status(); st.Connected {
				t.Fatal("failed login stored credentials")
			}
		})
	}
}
func TestNetworkErrorsRedacted(t *testing.T) {
	m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) { return nil, errors.New("private-refresh") })
	seed(t, m, true)
	if _, err := m.Token(context.Background()); !errors.Is(err, ErrOAuth) || strings.Contains(err.Error(), "private-refresh") {
		t.Fatal(err)
	}
}

func TestRedirectNotFollowed(t *testing.T) {
	var calls int
	m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) {
		calls++
		res := response(307, `{}`)
		res.Header.Set("Location", "https://untrusted.invalid/steal")
		return res, nil
	})
	seed(t, m, true)
	if tok, err := m.Token(context.Background()); tok != "" || !errors.Is(err, ErrOAuth) || calls != 1 {
		t.Fatal("redirect followed or accepted", calls, err)
	}
}

type coordinatedStore struct{ secrets.Store }

func (coordinatedStore) IsCoordinated() bool                                         { return true }
func (coordinatedStore) CredentialRevision(context.Context, string) (string, error)  { return "", nil }
func (coordinatedStore) SetAtRevision(context.Context, string, string, string) error { return nil }
func TestCoordinatedStoreFailsClosed(t *testing.T) {
	if _, err := NewManager(coordinatedStore{secrets.NewMemory()}, "test", Config{ClientID: "test", Scopes: []string{"scope"}}); err == nil {
		t.Fatal("bypassed credential revision fencing")
	}
}
