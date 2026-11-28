package googleworkspace

import (
	"context"
	"errors"
	"net"
	"net/http"
	"net/url"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
)

// Only an in-memory fake; never opens the native secrets backend.
type lifecycleStore struct {
	secrets.Store
	mu       sync.Mutex
	revision string
}

func (s *lifecycleStore) IsCoordinated() bool { return true }
func (s *lifecycleStore) CredentialRevision(context.Context, string) (string, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.revision, nil
}
func (s *lifecycleStore) SetAtRevision(ctx context.Context, k, r, v string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return ErrCredential
	}
	s.revision += "n"
	return s.Set(k, v)
}
func (s *lifecycleStore) CredentialSnapshot(ctx context.Context, k string) (secrets.CredentialSnapshot, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	v, e := s.Get(k)
	return secrets.CredentialSnapshot{Payload: v, Revision: s.revision}, e
}
func (s *lifecycleStore) AdmitAttempt(ctx context.Context, k, r string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return ErrCredential
	}
	return ctx.Err()
}
func (s *lifecycleStore) RefreshSnapshot(context.Context, string, string, func(context.Context, string) (string, error)) (secrets.CredentialSnapshot, error) {
	return secrets.CredentialSnapshot{}, ErrCredential
}
func (s *lifecycleStore) DeleteAtRevision(ctx context.Context, k, r string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return ErrCredential
	}
	s.revision += "n"
	return s.Delete(k)
}
func enabledConfig() config.GoogleWorkspaceConfig {
	return config.GoogleWorkspaceConfig{Enabled: true, Connection: "test", ClientID: "offline-test.apps.googleusercontent.com", ClientSecret: "public-test-metadata", ScopesApproved: true, Scopes: []string{"openid", "email"}, Topology: "same-desktop"}
}
func TestLifecycleSetupHasNoSideEffects(t *testing.T) {
	for _, c := range []config.GoogleWorkspaceConfig{{}, {Enabled: true}, func() config.GoogleWorkspaceConfig { c := enabledConfig(); c.ScopesApproved = false; return c }(), func() config.GoogleWorkspaceConfig { c := enabledConfig(); c.Topology = "remote"; return c }()} {
		l := NewLifecycle(context.Background(), c, secrets.Options{}, LifecycleDependencies{OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
			t.Fatal("opened store for missing setup")
			return nil, nil
		}, OpenBrowser: func(context.Context, string) error { t.Fatal("opened browser"); return nil }, Client: &http.Client{Transport: transport(func(*http.Request) (*http.Response, error) { t.Fatal("HTTP during setup"); return nil, nil })}})
		if st, err := l.Status(context.Background()); err != nil || st.State != "setup-required" || st.Action == "" {
			t.Fatal(st)
		}
		if !errors.Is(l.Connect(context.Background()), ErrSetupRequired) || !errors.Is(l.Disconnect(context.Background()), ErrSetupRequired) {
			t.Fatal("setup admission")
		}
		l.Close()
	}
}
func TestLifecycleConfiguredConnectStatusDisconnect(t *testing.T) {
	s := &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}
	opens := 0
	l := NewLifecycle(context.Background(), enabledConfig(), secrets.Options{}, LifecycleDependencies{OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) { opens++; return s, nil }, OpenBrowser: func(ctx context.Context, target string) error {
		u, e := url.Parse(target)
		if e != nil {
			return e
		}
		q := u.Query()
		req, e := http.NewRequestWithContext(ctx, "GET", q.Get("redirect_uri")+"?"+url.Values{"state": {q.Get("state")}, "code": {"fake-code"}}.Encode(), nil)
		if e != nil {
			return e
		}
		r, e := http.DefaultClient.Do(req)
		if e == nil {
			r.Body.Close()
		}
		return e
	}, Client: &http.Client{Transport: transport(func(r *http.Request) (*http.Response, error) {
		switch r.URL.String() {
		case identityURL:
			if r.Header.Get("Authorization") != "Bearer access" {
				t.Error("identity authentication")
			}
			return response(200, `{"sub":"immutable","email":"verified@example.test","email_verified":true}`), nil
		case tokenURL:
			return response(200, `{"access_token":"access","refresh_token":"refresh","token_type":"Bearer","expires_in":3600,"scope":"openid email"}`), nil
		case revokeURL:
			return response(200, ""), nil
		}
		t.Fatal("unexpected endpoint", r.URL)
		return nil, nil
	})}})
	defer l.Close()
	if st, err := l.Status(context.Background()); err != nil || st.State != "disconnected" {
		t.Fatal(st)
	}
	if e := l.Connect(context.Background()); e != nil {
		t.Fatal(e)
	}
	if st, err := l.Status(context.Background()); err != nil || st.State != "connected" || st.Account.Subject != "immutable" || st.Account.Email != "verified@example.test" {
		t.Fatal(st)
	}
	if e := l.Disconnect(context.Background()); e != nil {
		t.Fatal(e)
	}
	if st, err := l.Status(context.Background()); err != nil || st.State != "disconnected" {
		t.Fatal(st)
	}
	if opens != 1 {
		t.Fatal("store/manager recreated", opens)
	}
	l.Fence()
	if !errors.Is(l.Connect(context.Background()), ErrStopped) {
		t.Fatal("work admitted after fence")
	}
}
func TestLifecycleCloseCancelsAndDrainsBrowser(t *testing.T) {
	started := make(chan struct{})
	done := make(chan error, 1)
	l := NewLifecycle(context.Background(), enabledConfig(), secrets.Options{}, LifecycleDependencies{OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
		return &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}, nil
	}, OpenBrowser: func(ctx context.Context, _ string) error { close(started); <-ctx.Done(); return ctx.Err() }})
	go func() { done <- l.Connect(context.Background()) }()
	<-started
	closed := make(chan struct{})
	go func() { l.Close(); close(closed) }()
	select {
	case <-closed:
	case <-time.After(3 * time.Second):
		t.Fatal("close did not cancel and drain")
	}
	if e := <-done; !errors.Is(e, context.Canceled) {
		t.Fatal(e)
	}
}

// The lifecycle must pass the attempt deadline, not just its cancellation root,
// to a synchronous opener (such as exec.CommandContext).
func TestLifecycleBrowserReceivesAttemptDeadline(t *testing.T) {
	var deadline time.Time
	l := NewLifecycle(context.Background(), enabledConfig(), secrets.Options{}, LifecycleDependencies{
		OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
			return &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}, nil
		},
		OpenBrowser: func(ctx context.Context, _ string) error {
			deadline, _ = ctx.Deadline()
			return errors.New("offline opener stop")
		},
	})
	defer l.Close()
	before := time.Now()
	if err := l.Connect(context.Background()); err == nil {
		t.Fatal("expected opener failure")
	}
	if deadline.IsZero() {
		t.Fatal("browser context lacks Login's five-minute attempt deadline")
	}
	if deadline.Before(before.Add(5*time.Minute)) || deadline.After(time.Now().Add(5*time.Minute)) {
		t.Fatalf("unexpected attempt deadline: %v", deadline)
	}
}

func TestLifecycleBlockedOpenerCleanup(t *testing.T) {
	for _, cause := range []string{"attempt-timeout", "caller-cancellation", "shutdown"} {
		t.Run(cause, func(t *testing.T) {
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			type opened struct {
				ctx  context.Context
				host string
				err  error
			}
			started := make(chan opened, 1)
			l := NewLifecycle(context.Background(), enabledConfig(), secrets.Options{}, LifecycleDependencies{
				OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
					return &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}, nil
				},
				OpenBrowser: func(ctx context.Context, target string) error {
					u, err := url.Parse(target)
					if err != nil {
						started <- opened{err: err}
						return err
					}
					redirect, err := url.Parse(u.Query().Get("redirect_uri"))
					if err != nil {
						started <- opened{err: err}
						return err
					}
					// Verify this is a real listening callback, not merely a URL.
					conn, err := net.DialTimeout("tcp4", redirect.Host, time.Second)
					if err == nil {
						conn.Close()
					}
					started <- opened{ctx: ctx, host: redirect.Host, err: err}
					<-ctx.Done()
					return ctx.Err()
				},
				Client: &http.Client{Transport: transport(func(*http.Request) (*http.Response, error) {
					t.Error("unexpected provider HTTP")
					return nil, errors.New("offline")
				})},
			})
			// Even a regressed timeout must be canceled before test cleanup.
			defer func() { cancel(); l.Close() }()
			done := make(chan error, 1)
			timeout := loginAttemptTimeout
			if cause == "attempt-timeout" {
				timeout = 250 * time.Millisecond
			}
			go func() { done <- l.connect(ctx, timeout) }()
			var launch opened
			select {
			case launch = <-started:
			case <-time.After(3 * time.Second):
				t.Fatal("opener did not start")
			}
			if launch.err != nil {
				t.Fatal(launch.err)
			}
			closed := make(chan struct{})
			want := context.Canceled
			switch cause {
			case "attempt-timeout":
				want = context.DeadlineExceeded
			case "caller-cancellation":
				cancel()
			case "shutdown":
				go func() { l.Close(); close(closed) }()
			}
			select {
			case err := <-done:
				if !errors.Is(err, want) || !errors.Is(launch.ctx.Err(), want) {
					t.Fatalf("connect=%v, opener=%v; want %v", err, launch.ctx.Err(), want)
				}
			case <-time.After(3 * time.Second):
				t.Fatal("blocked opener did not cancel")
			}
			if conn, err := net.DialTimeout("tcp4", launch.host, time.Second); err == nil {
				conn.Close()
				t.Fatal("callback listener remains open")
			}
			// Bypass lifecycle admission to verify the manager mutex was released,
			// including after shutdown has fenced new lifecycle operations.
			status := make(chan error, 1)
			go func() { _, err := l.manager.Status(); status <- err }()
			select {
			case err := <-status:
				if err != nil {
					t.Fatal(err)
				}
			case <-time.After(3 * time.Second):
				t.Fatal("manager remains locked")
			}
			if cause != "shutdown" {
				go func() { l.Close(); close(closed) }()
			}
			select {
			case <-closed:
			case <-time.After(3 * time.Second):
				t.Fatal("lifecycle did not drain")
			}
		})
	}
}
