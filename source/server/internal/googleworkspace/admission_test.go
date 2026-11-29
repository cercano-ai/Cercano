package googleworkspace

import (
	"bytes"
	"context"
	"encoding/gob"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/secrets"
)

// Offline coordinated store: snapshot, refresh publication and admission are
// separate boundaries so tests can deterministically interleave other owners.
type admissionStore struct {
	*lifecycleStore
	beforeAdmit func()
	persistFail bool
	admissions  int
}

func (s *admissionStore) AdmitAttempt(ctx context.Context, k, r string) error {
	s.admissions++
	if s.beforeAdmit != nil {
		s.beforeAdmit()
	}
	return s.lifecycleStore.AdmitAttempt(ctx, k, r)
}
func (s *admissionStore) RefreshSnapshot(ctx context.Context, k, r string, issue func(context.Context, string) (string, error)) (secrets.CredentialSnapshot, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if r != s.revision {
		return secrets.CredentialSnapshot{}, ErrCredential
	}
	raw, err := s.Get(k)
	if err != nil {
		return secrets.CredentialSnapshot{}, err
	}
	next, err := issue(ctx, raw)
	if err != nil {
		return secrets.CredentialSnapshot{}, err
	}
	if err = ctx.Err(); err != nil {
		return secrets.CredentialSnapshot{}, err
	}
	if s.persistFail {
		return secrets.CredentialSnapshot{}, ErrCredential
	}
	if err = s.Set(k, next); err != nil {
		return secrets.CredentialSnapshot{}, err
	}
	s.revision += "n"
	return secrets.CredentialSnapshot{Payload: next, Revision: s.revision}, nil
}
func newAdmissionStore() *admissionStore {
	return &admissionStore{lifecycleStore: &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}}
}
func noAdmissionHTTP(t *testing.T) transport {
	return func(*http.Request) (*http.Response, error) {
		t.Error("unexpected provider request")
		return nil, ErrOAuth
	}
}
func requireNoAccess(t *testing.T, a AccessSnapshot, err error) {
	t.Helper()
	if err == nil || a.AccessToken() != "" || a.Revision() != "" || len(a.Scopes()) != 0 {
		t.Fatal("failed admission exposed metadata")
	}
}

func TestAccessSnapshotCoherenceAndImmutability(t *testing.T) {
	s := newAdmissionStore()
	m := manager(t, s, noAdmissionHTTP(t))
	seed(t, m, false)
	c, _ := m.load()
	c.Scopes = append(c.Scopes, "actual-extra-grant")
	if err := m.save(c); err != nil {
		t.Fatal(err)
	}
	a, err := m.AdmitAccess(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if a.AccessToken() != c.Access || a.Subject() != c.Subject || a.Email() != c.Email || a.ClientID() != c.ClientID || a.Revision() != "r" || !a.ExpiresAt().Equal(c.ExpiresAt) || len(a.Scopes()) != 3 {
		t.Fatal("snapshot was not the exact admitted grant")
	}
	grants := a.Scopes()
	grants[0] = "caller-mutation"
	if a.Scopes()[0] != "scope-a" {
		t.Fatal("caller mutated snapshot")
	}
	b, err := m.AdmitAccess(context.Background())
	if err != nil || b.Scopes()[0] != "scope-a" {
		t.Fatal("caller mutated future admission")
	}
	// Legacy Token uses the same coordinated admission, not a separate read path.
	if tok, err := m.Token(context.Background()); err != nil || tok != a.AccessToken() || s.admissions != 3 {
		t.Fatal("Token did not share admission")
	}
	for _, format := range []string{"%v", "%+v", "%#v", "%d", "%f", "%s", "%q", "%x", "%#x", "%100.4v"} {
		if text := fmt.Sprintf(format, a); strings.Contains(text, c.Access) || strings.Contains(text, c.Email) {
			t.Fatal("format leaked metadata")
		}
	}
	if _, err := json.Marshal(a); err == nil {
		t.Fatal("JSON serialized snapshot")
	}
	var buf bytes.Buffer
	if err := gob.NewEncoder(&buf).Encode(a); err == nil {
		t.Fatal("gob serialized snapshot")
	}
}

func TestAccessAdmissionRevisionAndDisconnectRaces(t *testing.T) {
	for _, cause := range []string{"replace", "disconnect", "refresh-publication"} {
		t.Run(cause, func(t *testing.T) {
			s := newAdmissionStore()
			m := manager(t, s, func(*http.Request) (*http.Response, error) {
				return response(200, `{"access_token":"new-access","token_type":"Bearer","expires_in":3600}`), nil
			})
			seed(t, m, cause == "refresh-publication")
			ready, release := make(chan struct{}), make(chan struct{})
			s.beforeAdmit = func() { close(ready); <-release }
			type result struct {
				a   AccessSnapshot
				err error
			}
			done := make(chan result, 1)
			go func() { a, err := m.AdmitAccess(context.Background()); done <- result{a, err} }()
			<-ready
			other := manager(t, s, func(*http.Request) (*http.Response, error) { return response(200, ""), nil })
			if cause == "disconnect" {
				if err := other.Disconnect(context.Background()); err != nil {
					t.Fatal(err)
				}
			} else {
				snap, err := s.CredentialSnapshot(context.Background(), m.key)
				if err != nil {
					t.Fatal(err)
				}
				if err := s.SetAtRevision(context.Background(), m.key, snap.Revision, snap.Payload); err != nil {
					t.Fatal(err)
				}
			}
			close(release)
			r := <-done
			requireNoAccess(t, r.a, r.err)
		})
	}
}

func TestAccessRefreshMetadata(t *testing.T) {
	for _, scopeResponse := range []string{"", `,"scope":"scope-b scope-a extra"`} {
		s := newAdmissionStore()
		m := manager(t, s, func(*http.Request) (*http.Response, error) {
			return response(200, `{"access_token":"new-access","refresh_token":"rotated-private","token_type":"Bearer","expires_in":3600`+scopeResponse+`}`), nil
		})
		seed(t, m, true)
		now := time.Now()
		m.now = func() time.Time { return now }
		a, err := m.AdmitAccess(context.Background())
		if err != nil {
			t.Fatal(err)
		}
		wantScopes := 2
		if scopeResponse != "" {
			wantScopes = 3
		}
		if a.AccessToken() != "new-access" || a.Revision() != "rn" || !a.ExpiresAt().Equal(now.Add(time.Hour)) || a.Subject() != "test-subject" || a.Email() != "test@example.test" || a.ClientID() != m.config.ClientID || len(a.Scopes()) != wantScopes {
			t.Fatal("refresh metadata incoherent")
		}
		persisted, err := m.load()
		if err != nil || persisted.Refresh != "rotated-private" || persisted.Access != a.AccessToken() || !persisted.ExpiresAt.Equal(a.ExpiresAt()) {
			t.Fatal("metadata differs from committed record")
		}
	}
}

func TestAccessAdmissionFailsClosed(t *testing.T) {
	for _, cause := range []string{"legacy", "canceled", "cancel-during-admission", "expiry-during-admission", "persist-failure", "blank-token", "blank-subject", "blank-email", "blank-revision"} {
		t.Run(cause, func(t *testing.T) {
			s := newAdmissionStore()
			m := manager(t, s, func(*http.Request) (*http.Response, error) {
				return response(200, `{"access_token":"new-access","token_type":"Bearer","expires_in":3600}`), nil
			})
			seed(t, m, cause == "persist-failure")
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			switch cause {
			case "legacy":
				m.store = s.Store
			case "canceled":
				cancel()
			case "cancel-during-admission":
				s.beforeAdmit = cancel
			case "expiry-during-admission":
				s.beforeAdmit = func() { m.now = func() time.Time { return time.Now().Add(2 * time.Hour) } }
			case "persist-failure":
				s.persistFail = true
			case "blank-revision":
				s.revision = " "
			default:
				c, _ := m.load()
				switch cause {
				case "blank-token":
					c.Access = " \t"
				case "blank-subject":
					c.Subject = " "
				case "blank-email":
					c.Email = " "
				}
				if err := m.save(c); err != nil {
					t.Fatal(err)
				}
			}
			a, err := m.AdmitAccess(ctx)
			requireNoAccess(t, a, err)
			if cause == "persist-failure" {
				c, _ := m.load()
				if c.Access != "old-access" || s.admissions != 0 {
					t.Fatal("uncommitted refresh admitted")
				}
			}
			if cause == "canceled" && !errors.Is(err, context.Canceled) {
				t.Fatal(err)
			}
		})
	}
}

func TestLifecycleAccessAdmission(t *testing.T) {
	s := newAdmissionStore()
	m := manager(t, s, noAdmissionHTTP(t))
	seed(t, m, false)
	ctx, cancel := context.WithCancel(context.Background())
	l := &Lifecycle{ctx: ctx, cancel: cancel, manager: m}
	if _, err := l.admitAccess(context.Background()); err != nil {
		t.Fatal(err)
	}
	ready := make(chan struct{})
	s.beforeAdmit = func() { close(ready); <-ctx.Done() }
	type result struct {
		a   AccessSnapshot
		err error
	}
	done := make(chan result, 1)
	go func() { a, err := l.admitAccess(context.Background()); done <- result{a, err} }()
	<-ready
	l.Close()
	r := <-done
	requireNoAccess(t, r.a, r.err)
	if !errors.Is(r.err, context.Canceled) {
		t.Fatal(r.err)
	}
	a, err := l.admitAccess(context.Background())
	requireNoAccess(t, a, err)
	if !errors.Is(err, ErrStopped) {
		t.Fatal(err)
	}
}
