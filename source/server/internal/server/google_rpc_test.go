package server

import (
	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"context"
	"errors"
	"google.golang.org/grpc"
	"google.golang.org/grpc/peer"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"testing"
	"time"
)

type rpcGoogleStore struct {
	secrets.Store
	mu       sync.Mutex
	revision string
}

func (s *rpcGoogleStore) IsCoordinated() bool { return true }
func (s *rpcGoogleStore) CredentialRevision(context.Context, string) (string, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.revision, nil
}
func (s *rpcGoogleStore) SetAtRevision(ctx context.Context, k, r, v string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return googleworkspace.ErrCredential
	}
	s.revision += "n"
	return s.Set(k, v)
}
func (s *rpcGoogleStore) CredentialSnapshot(ctx context.Context, k string) (secrets.CredentialSnapshot, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	v, e := s.Get(k)
	return secrets.CredentialSnapshot{Payload: v, Revision: s.revision}, e
}
func (s *rpcGoogleStore) AdmitAttempt(ctx context.Context, k, r string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return googleworkspace.ErrCredential
	}
	return ctx.Err()
}
func (s *rpcGoogleStore) RefreshSnapshot(context.Context, string, string, func(context.Context, string) (string, error)) (secrets.CredentialSnapshot, error) {
	return secrets.CredentialSnapshot{}, googleworkspace.ErrCredential
}
func (s *rpcGoogleStore) DeleteAtRevision(ctx context.Context, k, r string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return googleworkspace.ErrCredential
	}
	s.revision += "n"
	return s.Delete(k)
}

type googleTransport func(*http.Request) (*http.Response, error)

func (f googleTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }
func googleRPCFixture(t *testing.T, browser func(context.Context, string) error, body string, options ...func(*googleworkspace.LifecycleDependencies)) (*Server, *agentclient.Client) {
	t.Helper()
	s := &Server{}
	cfg := config.Config{GoogleWorkspace: config.GoogleWorkspaceConfig{Enabled: true, Connection: "rpc-test", ClientID: "offline-test.apps.googleusercontent.com", ClientSecret: "fake-public-metadata", ScopesApproved: true, Scopes: []string{"openid", "email"}, Topology: "same-desktop"}}
	deps := googleworkspace.LifecycleDependencies{OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
		return &rpcGoogleStore{Store: secrets.NewMemory(), revision: "r"}, nil
	}, OpenBrowser: browser, Client: &http.Client{Transport: googleTransport(func(r *http.Request) (*http.Response, error) {
		b := body
		if strings.Contains(r.URL.Path, "userinfo") {
			b = `{"sub":"subject","email":"fake@example.test","email_verified":true}`
		} else if strings.Contains(r.URL.Path, "revoke") {
			b = ""
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(b)), Header: make(http.Header)}, nil
	})}}
	for _, option := range options {
		option(&deps)
	}
	err := s.InitializeGoogle(context.Background(), cfg, deps)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { s.Shutdown() })
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	gs := grpc.NewServer()
	proto.RegisterAgentServer(gs, s)
	go gs.Serve(l)
	t.Cleanup(gs.Stop)
	c, err := agentclient.Dial(context.Background(), l.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { c.Close() })
	return s, c
}
func fakeGoogleBrowser(ctx context.Context, target string) error {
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
}
func TestGoogleRPCConnectStatusDisconnect(t *testing.T) {
	_, c := googleRPCFixture(t, fakeGoogleBrowser, `{"access_token":"ACCESS_SENTINEL","refresh_token":"REFRESH_SENTINEL","token_type":"Bearer","expires_in":3600,"scope":"openid email"}`)
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	st, e := c.GoogleStatus(ctx)
	if e != nil || st.State != "disconnected" {
		t.Fatal(st, e)
	}
	// Reconnect uses the same authorization RPC with existing credentials.
	for attempt := 0; attempt < 2; attempt++ {
		ch, e := c.ConnectGoogle(ctx)
		if e != nil {
			t.Fatal(e)
		}
		var last *proto.GoogleAccountStatus
		for v := range ch {
			if v.Err != nil {
				t.Fatal(v.Err)
			}
			last = v.Status
			if strings.Contains(last.String(), "SENTINEL") {
				t.Fatal("credential leaked")
			}
		}
		if last == nil || last.State != "connected" || last.UpstreamState != "setup-required" || last.Email != "fake@example.test" {
			t.Fatal(last)
		}
	}
	st, e = c.GoogleStatus(ctx)
	if e != nil || !st.CredentialConnected {
		t.Fatal(st, e)
	}
	st, e = c.DisconnectGoogle(ctx)
	if e != nil || !st.LocalRemoved || st.State != "disconnected" {
		t.Fatal(st, e)
	}
}
func TestGoogleRPCCloseAndShutdownCancel(t *testing.T) {
	for _, cause := range []string{"client", "shutdown", "caller"} {
		t.Run(cause, func(t *testing.T) {
			started := make(chan struct{})
			done := make(chan struct{})
			s, c := googleRPCFixture(t, func(ctx context.Context, _ string) error { close(started); <-ctx.Done(); close(done); return ctx.Err() }, "")
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			ch, e := c.ConnectGoogle(ctx)
			if e != nil {
				t.Fatal(e)
			}
			select {
			case <-started:
			case <-time.After(3 * time.Second):
				t.Fatal("browser not started")
			}
			switch cause {
			case "client":
				c.Close()
			case "shutdown":
				s.Shutdown()
			case "caller":
				cancel()
			}
			select {
			case <-done:
			case <-time.After(3 * time.Second):
				t.Fatal("browser not cancelled")
			}
			for range ch {
			}
		})
	}
}
func TestGoogleRPCPeerAndFailures(t *testing.T) {
	for _, addr := range []net.Addr{nil, &net.TCPAddr{IP: net.ParseIP("192.0.2.2")}, &net.UnixAddr{Name: "local", Net: "unix"}} {
		if localGooglePeer(peer.NewContext(context.Background(), &peer.Peer{Addr: addr})) {
			t.Fatal("unsafe peer")
		}
	}
	if !localGooglePeer(peer.NewContext(context.Background(), &peer.Peer{Addr: &net.TCPAddr{IP: net.ParseIP("::1")}})) {
		t.Fatal("local peer rejected")
	}
	for _, v := range []struct {
		err   error
		state string
	}{{googleworkspace.ErrStopped, "stopped"}, {googleworkspace.ErrSetupRequired, "setup-required"}, {googleworkspace.ErrCredential, "storage-unavailable"}, {googleworkspace.ErrScopes, "insufficient-grant"}, {googleworkspace.ErrLoginRequired, "reauthentication-required"}, {errors.New("Google Workspace consent denied"), "permission-declined"}, {errors.New("ACCESS_SENTINEL"), "upstream-unavailable"}} {
		r := googleFailure(v.err, true)
		if r.State != v.state || strings.Contains(r.String(), "SENTINEL") {
			t.Fatal(r)
		}
	}
}

func TestGoogleRPCFailureBoundaries(t *testing.T) {
	for _, tc := range []struct {
		name, body, want string
		browser          func(context.Context, string) error
		option           func(*googleworkspace.LifecycleDependencies)
	}{
		{name: "declined", want: "permission-declined", browser: func(ctx context.Context, target string) error {
			u, _ := url.Parse(target)
			q := u.Query()
			req, _ := http.NewRequestWithContext(ctx, "GET", q.Get("redirect_uri")+"?"+url.Values{"state": {q.Get("state")}, "error": {"access_denied"}}.Encode(), nil)
			resp, err := http.DefaultClient.Do(req)
			if err == nil {
				resp.Body.Close()
			}
			return err
		}},
		{name: "partial-grant", browser: fakeGoogleBrowser, body: `{"access_token":"ACCESS_SENTINEL","refresh_token":"REFRESH_SENTINEL","token_type":"Bearer","expires_in":3600,"scope":"openid"}`, want: "insufficient-grant"},
		{name: "upstream", browser: fakeGoogleBrowser, body: `not-json ACCESS_SENTINEL`, want: "upstream-unavailable"},
		{name: "storage", browser: fakeGoogleBrowser, want: "storage-unavailable", option: func(d *googleworkspace.LifecycleDependencies) {
			d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) {
				return nil, errors.New("STORAGE_SENTINEL")
			}
		}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var opts []func(*googleworkspace.LifecycleDependencies)
			if tc.option != nil {
				opts = append(opts, tc.option)
			}
			_, c := googleRPCFixture(t, tc.browser, tc.body, opts...)
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			defer cancel()
			ch, err := c.ConnectGoogle(ctx)
			if err != nil {
				t.Fatal(err)
			}
			var last *proto.GoogleAccountStatus
			for v := range ch {
				if v.Err != nil {
					t.Fatal(v.Err)
				}
				last = v.Status
				if strings.Contains(last.String(), "SENTINEL") {
					t.Fatal("credential leaked")
				}
			}
			if last == nil || last.State != tc.want || last.UpstreamState != "disabled" {
				t.Fatal(last)
			}
		})
	}
}

func TestGoogleRPCFailedRevocation(t *testing.T) {
	_, c := googleRPCFixture(t, fakeGoogleBrowser, `{"access_token":"ACCESS_SENTINEL","refresh_token":"REFRESH_SENTINEL","token_type":"Bearer","expires_in":3600,"scope":"openid email"}`, func(d *googleworkspace.LifecycleDependencies) {
		original := d.Client.Transport
		d.Client.Transport = googleTransport(func(r *http.Request) (*http.Response, error) {
			if strings.Contains(r.URL.Path, "revoke") {
				return &http.Response{StatusCode: 503, Body: io.NopCloser(strings.NewReader("UPSTREAM_SENTINEL")), Header: make(http.Header)}, nil
			}
			return original.RoundTrip(r)
		})
	})
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	ch, err := c.ConnectGoogle(ctx)
	if err != nil {
		t.Fatal(err)
	}
	for v := range ch {
		if v.Err != nil {
			t.Fatal(v.Err)
		}
	}
	st, err := c.DisconnectGoogle(ctx)
	if err != nil || !st.LocalRemoved || !st.RevocationUnconfirmed || st.State != "disconnected" || strings.Contains(st.String(), "SENTINEL") {
		t.Fatal(st, err)
	}
	st, err = c.GoogleStatus(ctx)
	if err != nil || st.CredentialConnected || st.State != "disconnected" {
		t.Fatal(st, err)
	}
}

type googlePeerStream struct {
	proto.Agent_ConnectGoogleServer
	ctx    context.Context
	result *proto.GoogleAccountStatus
}

func (s *googlePeerStream) Context() context.Context                { return s.ctx }
func (s *googlePeerStream) Send(v *proto.GoogleAccountStatus) error { s.result = v; return nil }
func TestGoogleRPCRejectsRemoteBeforeBrowser(t *testing.T) {
	s, _ := googleRPCFixture(t, func(context.Context, string) error { t.Error("unsafe browser launch"); return nil }, "")
	stream := &googlePeerStream{ctx: peer.NewContext(context.Background(), &peer.Peer{Addr: &net.TCPAddr{IP: net.ParseIP("192.0.2.8")}})}
	if err := s.ConnectGoogle(&proto.GoogleAccountRequest{}, stream); err != nil {
		t.Fatal(err)
	}
	if stream.result == nil || stream.result.State != "unsupported-topology" {
		t.Fatal(stream.result)
	}
}
