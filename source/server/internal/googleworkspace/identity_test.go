package googleworkspace

import (
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"strings"
	"testing"

	"cercano/source/server/internal/secrets"
)

func TestIdentityValidationAndRefreshBinding(t *testing.T) {
	for _, tc := range []struct {
		name, identity string
		status         int
		want           error
	}{
		{"verified", `{"sub":"test-subject","email":"new@example.test","email_verified":true}`, 200, nil},
		{"mismatch", `{"sub":"other-subject","email":"test@example.test","email_verified":true}`, 200, ErrIdentityMismatch},
		{"unverified", `{"sub":"test-subject","email":"test@example.test","email_verified":false}`, 200, ErrIdentity},
		{"no-subject", `{"email":"test@example.test","email_verified":true}`, 200, ErrIdentity},
		{"no-email", `{"sub":"test-subject","email_verified":true}`, 200, ErrIdentity},
		{"unauthorized", `private-refresh`, 401, ErrIdentity},
		{"redirect", ``, 302, ErrIdentity},
		{"invalid-json", `{"sub":`, 200, ErrIdentity},
		{"oversized", strings.Repeat("x", 70000), 200, ErrIdentity},
	} {
		t.Run(tc.name, func(t *testing.T) {
			store := secrets.NewMemory()
			m, e := NewManager(store, "test", Config{ClientID: "configured-test-client", Scopes: []string{"scope-a", "scope-b"}, Client: &http.Client{Transport: transport(func(r *http.Request) (*http.Response, error) {
				if r.URL.String() == identityURL {
					if r.Method != "GET" || r.Header.Get("Authorization") != "Bearer new-access" || r.URL.RawQuery != "" {
						t.Error("identity request not fixed authenticated HTTPS endpoint")
					}
					return response(tc.status, tc.identity), nil
				}
				if r.URL.String() != tokenURL {
					t.Fatal("unexpected request", r.URL)
				}
				return response(200, `{"access_token":"new-access","refresh_token":"rotated","token_type":"Bearer","expires_in":3600}`), nil
			})}})
			if e != nil {
				t.Fatal(e)
			}
			seed(t, m, true)
			before, _ := store.Get(m.key)
			_, e = m.Token(context.Background())
			if !errors.Is(e, tc.want) {
				t.Fatal(e, tc.want)
			}
			after, _ := store.Get(m.key)
			if tc.want != nil {
				if after != before {
					t.Fatal("invalid identity published")
				}
				if strings.Contains(e.Error(), "private-refresh") {
					t.Fatal("secret exposed")
				}
			} else {
				var c credential
				if json.Unmarshal([]byte(after), &c) != nil || c.Subject != "test-subject" || c.Email != "new@example.test" {
					t.Fatal("validated identity not persisted")
				}
			}
		})
	}
}
func TestLegacyIdentityRequiresReauthentication(t *testing.T) {
	m := manager(t, secrets.NewMemory(), func(*http.Request) (*http.Response, error) { t.Fatal("HTTP for legacy identity"); return nil, nil })
	seed(t, m, false)
	raw, _ := m.store.Get(m.key)
	var c map[string]any
	_ = json.Unmarshal([]byte(raw), &c)
	delete(c, "subject")
	delete(c, "email")
	b, _ := json.Marshal(c)
	_ = m.store.Set(m.key, string(b))
	if _, e := m.Status(); !errors.Is(e, ErrIdentity) {
		t.Fatal(e)
	}
	if _, e := m.Token(context.Background()); !errors.Is(e, ErrIdentity) {
		t.Fatal(e)
	}
}
