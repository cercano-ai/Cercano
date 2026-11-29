package googleworkspace

import (
	"context"
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"testing"
	"time"

	"cercano/source/server/internal/secrets"
)

func TestGrantExpiryOrigin(t *testing.T) {
	start := time.Date(2026, 11, 28, 12, 0, 0, 0, time.UTC)
	now := start
	m, err := NewManager(secrets.NewMemory(), "test", Config{ClientID: "test-client", Scopes: []string{"scope-a"}, Client: &http.Client{Transport: transport(func(r *http.Request) (*http.Response, error) {
		switch r.URL.String() {
		case tokenURL:
			now = now.Add(2 * time.Second)
			return response(200, `{"access_token":"new-access","refresh_token":"new-refresh","token_type":"Bearer","expires_in":60,"scope":"scope-a"}`), nil
		case identityURL:
			now = now.Add(10 * time.Second)
			return response(200, `{"sub":"test-subject","email":"test@example.test","email_verified":true}`), nil
		default:
			t.Fatalf("unexpected request: %s", r.URL)
			return nil, nil
		}
	})}})
	if err != nil {
		t.Fatal(err)
	}
	m.now = func() time.Time { return now }
	c, err := m.grant(context.Background(), url.Values{"grant_type": {"authorization_code"}}, nil)
	if err != nil {
		t.Fatal(err)
	}
	want := start.Add(time.Minute)
	if !c.ExpiresAt.Equal(want) {
		t.Fatalf("expiry = %s; want request-start expiry %s (validation completed %s)", c.ExpiresAt, want, now)
	}
}

// No sleeping, sockets, account, or keychain: all latency is fake clock movement.
func TestGrantExpiryValidationWindow(t *testing.T) {
	for _, delay := range []time.Duration{30*time.Second - time.Nanosecond, 30 * time.Second, 31 * time.Second, 61 * time.Second} {
		for _, kind := range []string{"authorization_code", "refresh_token"} {
			for _, refresh := range []string{"rotated-refresh", ""} {
				t.Run(fmt.Sprintf("%s/refresh=%t/delay=%s", kind, refresh != "", delay), func(t *testing.T) {
					start := time.Date(2026, 11, 28, 12, 0, 0, 0, time.UTC)
					now := start
					revoked := 0
					m, err := NewManager(secrets.NewMemory(), "test", Config{ClientID: "test-client", Scopes: []string{"scope-a"}, Client: &http.Client{Transport: transport(func(r *http.Request) (*http.Response, error) {
						switch r.URL.String() {
						case tokenURL:
							return response(200, fmt.Sprintf(`{"access_token":"new-access","refresh_token":%q,"token_type":"Bearer","expires_in":60,"scope":"scope-a"}`, refresh)), nil
						case identityURL:
							now = now.Add(delay)
							return response(200, `{"sub":"test-subject","email":"test@example.test","email_verified":true}`), nil
						case revokeURL:
							revoked++
							if err := r.ParseForm(); err != nil {
								t.Fatal(err)
							}
							want := refresh
							if want == "" {
								want = "new-access"
							}
							if r.Form.Get("token") != want {
								t.Fatal("wrong cleanup token")
							}
							return response(200, ""), nil
						default:
							t.Fatalf("unexpected request: %s", r.URL)
							return nil, nil
						}
					})}})
					if err != nil {
						t.Fatal(err)
					}
					m.now = func() time.Time { return now }
					old := credential{Subject: "test-subject", Email: "test@example.test", ClientID: m.config.ClientID, Access: "old-access", Refresh: "old-refresh", ExpiresAt: start.Add(-time.Hour), Scopes: m.config.Scopes}
					if err := m.save(old); err != nil {
						t.Fatal(err)
					}
					before, err := m.store.Get(m.key)
					if err != nil {
						t.Fatal(err)
					}
					var access string
					var next credential
					if kind == "refresh_token" {
						access, err = m.Token(context.Background())
					} else {
						next, err = m.grant(context.Background(), url.Values{"grant_type": {kind}}, nil)
						// Same publication boundary as login, without a loopback listener/browser.
						if err == nil && refresh != "" {
							err = m.saveAt(context.Background(), next, "")
						}
						access = next.Access
					}
					after, readErr := m.store.Get(m.key)
					if readErr != nil {
						t.Fatal(readErr)
					}
					if delay >= 30*time.Second {
						if !errors.Is(err, ErrOAuth) || access != "" {
							t.Fatalf("unusable token returned: access=%q err=%v", access, err)
						}
						if after != before {
							t.Fatal("unusable grant published")
						}
						wantRevoked := 0
						if kind == "authorization_code" {
							wantRevoked = 1
						}
						if revoked != wantRevoked {
							t.Fatalf("revocations=%d, want %d", revoked, wantRevoked)
						}
					} else {
						if err != nil || access != "new-access" {
							t.Fatalf("usable token rejected: %v", err)
						}
						saved := next
						if kind == "refresh_token" || refresh != "" {
							saved, err = m.load()
						}
						if err != nil {
							t.Fatal(err)
						}
						if !saved.ExpiresAt.Equal(start.Add(time.Minute)) {
							t.Fatal("expiry extended")
						}
						wantRefresh := refresh
						if kind == "refresh_token" && refresh == "" {
							wantRefresh = "old-refresh"
						}
						if saved.Refresh != wantRefresh {
							t.Fatal("refresh inheritance/rotation changed")
						}
						if revoked != 0 {
							t.Fatal("usable grant revoked")
						}
					}
				})
			}
		}
	}
}
