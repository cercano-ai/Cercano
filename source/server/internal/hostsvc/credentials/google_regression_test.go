//go:build darwin || linux

package credentials

import (
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/secrets"
)

func TestGoogleLoggedOutDisconnectFencesLogin(t *testing.T) {
	for _, repeated := range []bool{false, true} {
		t.Run(map[bool]string{false: "initial", true: "repeated"}[repeated], func(t *testing.T) {
			ctx := context.Background()
			s := googleOpen(t, secrets.NewMemory(), googleRoot(t), secrets.Options{})
			m := googleManager(t, s, func(*http.Request) (*http.Response, error) {
				t.Fatal("logged-out disconnect must not revoke")
				return nil, nil
			}, secrets.Options{})
			if repeated {
				if err := m.Disconnect(ctx); err != nil {
					t.Fatal(err)
				}
			}
			rev, err := s.(secrets.Coordinated).CredentialRevision(ctx, googleTestKey)
			if err != nil {
				t.Fatal(err)
			}
			if err = m.Disconnect(ctx); err != nil {
				t.Fatal(err)
			}
			if err = s.(secrets.Coordinated).SetAtRevision(ctx, googleTestKey, rev, googlePayload(false)); !errors.Is(err, ErrStale) {
				t.Fatalf("pending login not fenced: %v", err)
			}
		})
	}
}

func TestGoogleRejectsWritableAncestors(t *testing.T) {
	for _, mode := range []os.FileMode{0777, 0770} {
		t.Run(mode.String(), func(t *testing.T) {
			parent := googleRoot(t)
			if err := os.Chmod(parent, mode); err != nil {
				t.Fatal(err)
			}
			if _, err := newGoogleStore(context.Background(), secrets.NewMemory(), "test", filepath.Join(parent, "locks"), secrets.Options{}); !errors.Is(err, ErrCoordination) {
				t.Fatalf("accepted writable ancestor: %v", err)
			}
		})
	}
}

func TestGoogleRejectsReplacedAuthority(t *testing.T) {
	ctx := context.Background()
	root := googleRoot(t)
	s := googleOpen(t, secrets.NewMemory(), root, secrets.Options{}).(*googleStore)
	unlock, err := s.lock(ctx, googleTestKey)
	if err != nil {
		t.Fatal(err)
	}
	defer unlock()
	if err = os.Rename(root, root+"-old"); err != nil {
		t.Fatal(err)
	}
	if err = os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	if err = s.Set(googleTestKey, googlePayload(false)); !errors.Is(err, ErrCoordination) {
		t.Fatalf("replaced authority accepted: %v", err)
	}
}

type reconnectOnTombstone struct {
	*googleStore
	reconnect func(string)
}

func (s *reconnectOnTombstone) CredentialSnapshot(ctx context.Context, key string) (secrets.CredentialSnapshot, error) {
	snapshot, err := s.googleStore.CredentialSnapshot(ctx, key)
	if snapshot.Revision != "" {
		s.reconnect(snapshot.Revision)
	}
	return snapshot, err
}
func TestGoogleTombstoneDisconnectPreservesConcurrentReconnect(t *testing.T) {
	ctx := context.Background()
	base := googleOpen(t, secrets.NewMemory(), googleRoot(t), secrets.Options{}).(*googleStore)
	s := &reconnectOnTombstone{googleStore: base, reconnect: func(rev string) {
		if err := base.SetAtRevision(ctx, googleTestKey, rev, googlePayload(false)); err != nil {
			t.Fatal(err)
		}
	}}
	m := googleManager(t, s, func(*http.Request) (*http.Response, error) {
		t.Fatal("stale observer revoked reconnect")
		return nil, nil
	}, secrets.Options{})
	if err := m.Disconnect(ctx); !errors.Is(err, ErrStale) {
		t.Fatalf("stale disconnect: %v", err)
	}
	if _, err := base.Get(googleTestKey); err != nil {
		t.Fatal("reconnect deleted", err)
	}
}

// Legacy fixtures must fail before refresh, not leave a test waiting for HTTP.
func TestGoogleMissingValidatedIdentityPreventsRefresh(t *testing.T) {
	for _, missing := range []string{"both", "subject", "verified_email"} {
		t.Run(missing, func(t *testing.T) {
			ctx := context.Background()
			native := secrets.NewMemory()
			s := googleOpen(t, native, googleRoot(t), secrets.Options{})
			var payload map[string]any
			if err := json.Unmarshal([]byte(googlePayload(true)), &payload); err != nil {
				t.Fatal(err)
			}
			if missing == "both" {
				delete(payload, "subject")
				delete(payload, "verified_email")
			} else {
				delete(payload, missing)
			}
			raw, err := json.Marshal(payload)
			if err != nil {
				t.Fatal(err)
			}
			if err := s.Set(googleTestKey, string(raw)); err != nil {
				t.Fatal(err)
			}
			before, err := native.Get(googleTestKey)
			if err != nil {
				t.Fatal(err)
			}
			calls := 0
			m := googleManager(t, s, func(*http.Request) (*http.Response, error) {
				calls++
				return nil, errors.New("legacy identity reached HTTP")
			}, secrets.Options{})
			if token, err := m.Token(ctx); token != "" || !errors.Is(err, googleworkspace.ErrIdentity) {
				t.Fatalf("missing %s: token=%q err=%v", missing, token, err)
			}
			if calls != 0 {
				t.Fatalf("legacy identity made %d HTTP calls", calls)
			}
			if after, err := native.Get(googleTestKey); err != nil || after != before {
				t.Fatalf("legacy credential changed: %v", err)
			}
		})
	}
}
