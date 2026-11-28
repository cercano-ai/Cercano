package googleworkspace

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"errors"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"cercano/source/server/internal/secrets"
)

func randomToken() string {
	var b [32]byte
	_, _ = rand.Read(b[:])
	return base64.RawURLEncoding.EncodeToString(b[:])
}

type callback struct {
	code   string
	denied bool
}

// callbackHandler rejects unsolicited/ambiguous callbacks without consuming the
// attempt. Even provider errors require the correct state. No query is reflected.
func callbackHandler(host, state string, done chan<- callback) http.Handler {
	var once sync.Once
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("Referrer-Policy", "no-referrer")
		w.Header().Set("Content-Security-Policy", "default-src 'none'")
		q, err := url.ParseQuery(r.URL.RawQuery)
		validCode := len(q["code"]) == 1 && q.Get("code") != "" && len(q["error"]) == 0
		validError := len(q["error"]) == 1 && q.Get("error") != "" && len(q["code"]) == 0
		if err != nil || r.Method != http.MethodGet || r.URL.Path != "/google/callback" || r.Host != host || r.Header.Get("Origin") != "" || len(q["state"]) != 1 || subtle.ConstantTimeCompare([]byte(q.Get("state")), []byte(state)) != 1 || (!validCode && !validError) {
			http.Error(w, "Invalid sign-in callback", http.StatusBadRequest)
			return
		}
		accepted := false
		once.Do(func() { accepted = true; done <- callback{code: q.Get("code"), denied: validError} })
		if !accepted {
			http.Error(w, "Sign-in response already received", http.StatusConflict)
			return
		}
		_, _ = w.Write([]byte("Sign-in response received. Return to Cercano to check completion."))
	})
}

// Login opens a browser via the caller's existing platform opener. The browser
// and Manager must run on the same desktop; no remote-host/OOB fallback exists.
// The mutex intentionally serializes login with refresh/disconnect, as in the
// enterprise browser precedent. Context cancellation/timeout closes the listener.
func (m *Manager) Login(ctx context.Context, openBrowser func(string) error) error {
	if openBrowser == nil {
		return m.LoginContext(ctx, nil)
	}
	return m.LoginContext(ctx, func(_ context.Context, target string) error { return openBrowser(target) })
}

const loginAttemptTimeout = 5 * time.Minute

// LoginContext passes the bounded login-attempt context to the synchronous
// opener. The opener must honor cancellation; Login cannot interrupt an opener
// that ignores its context. Login is retained for legacy callback compatibility.
func (m *Manager) LoginContext(ctx context.Context, openBrowser func(context.Context, string) error) error {
	return m.login(ctx, openBrowser, loginAttemptTimeout)
}

// login accepts a shorter timeout for offline lifecycle regression tests.
func (m *Manager) login(ctx context.Context, openBrowser func(context.Context, string) error, timeout time.Duration) error {
	m.mu.Lock()
	defer m.mu.Unlock()
	if err := m.mutation(); err != nil {
		return err
	}
	if openBrowser == nil {
		return errors.New("Google Workspace browser opener required")
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	var revision string
	if secrets.IsCoordinated(m.store) {
		var err error
		revision, err = m.store.(secrets.Coordinated).CredentialRevision(ctx, m.key)
		if err != nil {
			return err
		}
	}
	ctx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	ln, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		return errors.New("Google Workspace callback unavailable")
	}
	defer ln.Close()
	host := ln.Addr().String()
	redirect := "http://" + host + "/google/callback"
	state, verifier := randomToken(), randomToken()
	hash := sha256.Sum256([]byte(verifier))
	done := make(chan callback, 1)
	srv := &http.Server{Handler: callbackHandler(host, state, done), ReadHeaderTimeout: 5 * time.Second, ReadTimeout: 5 * time.Second, WriteTimeout: 5 * time.Second, MaxHeaderBytes: 8192}
	defer srv.Close()
	go func() { _ = srv.Serve(ln) }()
	target := authorizeURL + "?" + url.Values{"client_id": {m.config.ClientID}, "redirect_uri": {redirect}, "response_type": {"code"}, "scope": {strings.Join(m.config.Scopes, " ")}, "state": {state}, "code_challenge": {base64.RawURLEncoding.EncodeToString(hash[:])}, "code_challenge_method": {"S256"}, "access_type": {"offline"}, "prompt": {"consent"}}.Encode()
	if openBrowser(ctx, target) != nil {
		if ctx.Err() != nil {
			return ctx.Err()
		}
		return errors.New("Google Workspace browser could not be opened")
	}
	var cb callback
	select {
	case <-ctx.Done():
		return ctx.Err()
	case cb = <-done:
	}
	if cb.denied {
		return errors.New("Google Workspace consent denied")
	}
	c, err := m.grant(ctx, url.Values{"grant_type": {"authorization_code"}, "code": {cb.code}, "code_verifier": {verifier}, "redirect_uri": {redirect}}, nil)
	if err != nil {
		return err
	}
	// Never reuse an older account's refresh token after a new browser sign-in.
	if c.Refresh == "" {
		err = ErrLoginRequired
	} else {
		err = m.saveAt(ctx, c, revision)
	}
	if err != nil {
		cleanup, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		token := c.Refresh
		if token == "" {
			token = c.Access
		}
		if m.revoke(cleanup, token) != nil {
			return errors.Join(err, ErrRevocation)
		}
		return err
	}
	return nil
}
