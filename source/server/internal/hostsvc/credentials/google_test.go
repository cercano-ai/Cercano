//go:build darwin || linux

package credentials

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"io/fs"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/secrets"
)

const googleTestKey = "google-workspace:test"
const googleTestSubject = "test-subject"
const googleTestEmail = "test@example.test"
const googleTestUserInfoURL = "https://openidconnect.googleapis.com/v1/userinfo"

func googleUserInfo(r *http.Request, access string) (*http.Response, error) {
	if r.Method != http.MethodGet || r.Header.Get("Authorization") != "Bearer "+access {
		return nil, errors.New("unexpected UserInfo authentication")
	}
	return googleResponse(200, `{"sub":"`+googleTestSubject+`","email":"`+googleTestEmail+`","email_verified":true}`), nil
}

type googleTransport func(*http.Request) (*http.Response, error)

func (f googleTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }
func googleResponse(code int, body string) *http.Response {
	return &http.Response{StatusCode: code, Body: io.NopCloser(strings.NewReader(body)), Header: make(http.Header)}
}
func googleRoot(t *testing.T) string {
	t.Helper()
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root = filepath.Join(root, "private-locks")
	if err := os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	return root
}
func googleOpen(t *testing.T, native secrets.Store, root string, options secrets.Options) secrets.Store {
	t.Helper()
	s, err := newGoogleStore(context.Background(), native, "test", root, options)
	if err != nil {
		t.Fatal(err)
	}
	return s
}
func googleManager(t *testing.T, s secrets.Store, f googleTransport, options secrets.Options) *googleworkspace.Manager {
	t.Helper()
	m, err := googleworkspace.NewManager(s, "test", googleworkspace.Config{ClientID: "test-client", Scopes: []string{"scope"}, Client: &http.Client{Transport: f}, Options: options})
	if err != nil {
		t.Fatal(err)
	}
	return m
}
func googlePayload(expired bool) string {
	expiry := time.Now().Add(time.Hour)
	if expired {
		expiry = time.Now().Add(-time.Hour)
	}
	b, _ := json.Marshal(map[string]any{"subject": googleTestSubject, "verified_email": googleTestEmail, "client_id": "test-client", "access": "old-access", "refresh": "old-refresh", "expires_at": expiry, "scopes": []string{"scope"}})
	return string(b)
}
func TestGoogleBootstrap(t *testing.T) {
	ctx := context.Background()
	native := secrets.NewMemory()
	root := googleRoot(t)
	s := googleOpen(t, native, root, secrets.Options{})
	rev, err := s.(secrets.Coordinated).CredentialRevision(ctx, googleTestKey)
	if err != nil || rev == "" {
		t.Fatal(rev, err)
	}
	s2 := googleOpen(t, native, root, secrets.Options{})
	rev2, _ := s2.(secrets.Coordinated).CredentialRevision(ctx, googleTestKey)
	if rev != rev2 {
		t.Fatal("reinitialized existing marker")
	}
	if _, err = s.Get(googleTestKey); !errors.Is(err, fs.ErrNotExist) {
		t.Fatal(err)
	}
	if _, err = s.Get("anthropic"); !errors.Is(err, ErrCoordination) {
		t.Fatal("other provider accessible", err)
	}
	raw, _ := native.Get(googleTestKey)
	record, err := decodeRecord(raw)
	if err != nil || record.State != "logged-out" || record.Payload != "" {
		t.Fatal(record, err)
	}
	for _, raw := range []string{"legacy-refresh", `{"version":2}`, ""} {
		n := secrets.NewMemory()
		_ = n.Set(googleTestKey, raw)
		if _, err := newGoogleStore(ctx, n, "test", googleRoot(t), secrets.Options{}); !errors.Is(err, ErrCoordination) {
			t.Fatal("accepted unknown record", err)
		}
		after, _ := n.Get(googleTestKey)
		if after != raw {
			t.Fatal("modified unrecognized record")
		}
	}
	n := secrets.NewMemory()
	if _, err := newGoogleStore(ctx, n, "test", googleRoot(t), secrets.Options{ReadOnly: true}); !errors.Is(err, secrets.ErrReadOnly) {
		t.Fatal(err)
	}
	if _, err := n.Get(googleTestKey); !errors.Is(err, fs.ErrNotExist) {
		t.Fatal("read-only initialized", err)
	}
	readOnly := googleOpen(t, native, root, secrets.Options{ReadOnly: true})
	if err := readOnly.(secrets.RevisionDeleter).DeleteAtRevision(ctx, googleTestKey, rev); !errors.Is(err, secrets.ErrReadOnly) {
		t.Fatal(err)
	}
	unlock, err := s.(*googleStore).lock(ctx, googleTestKey)
	if err != nil {
		t.Fatal(err)
	}
	_, err = newGoogleStore(ctx, native, "test", root, secrets.Options{})
	unlock()
	if !errors.Is(err, ErrBusy) {
		t.Fatal("bootstrap did not lock", err)
	}
	unsafe := filepath.Join(googleRoot(t), "public")
	if err := os.Mkdir(unsafe, 0755); err != nil {
		t.Fatal(err)
	}
	if _, err := newGoogleStore(ctx, native, "test", unsafe, secrets.Options{}); !errors.Is(err, ErrCoordination) {
		t.Fatal(err)
	}
}
func TestGoogleManagersRefreshAndLogout(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	native := secrets.NewMemory()
	root := googleRoot(t)
	s := googleOpen(t, native, root, secrets.Options{})
	s2 := googleOpen(t, native, root, secrets.Options{})
	if err := s.Set(googleTestKey, googlePayload(true)); err != nil {
		t.Fatal(err)
	}
	initial, _ := s.(secrets.Coordinated).CredentialRevision(ctx, googleTestKey)
	entered, release := make(chan struct{}), make(chan struct{})
	var calls, identities atomic.Int32
	transport := googleTransport(func(r *http.Request) (*http.Response, error) {
		switch r.URL.String() {
		case "https://oauth2.googleapis.com/revoke":
			return googleResponse(500, ""), nil
		case googleTestUserInfoURL:
			identities.Add(1)
			return googleUserInfo(r, "new-access")
		case "https://oauth2.googleapis.com/token":
			if calls.Add(1) != 1 {
				return nil, errors.New("refresh replayed")
			}
			close(entered)
			select {
			case <-release:
			case <-r.Context().Done():
				return nil, r.Context().Err()
			}
			return googleResponse(200, `{"access_token":"new-access","refresh_token":"rotated-refresh","token_type":"Bearer","expires_in":3600}`), nil
		default:
			return nil, errors.New("unexpected Google endpoint")
		}
	})
	m1 := googleManager(t, s, transport, secrets.Options{})
	m2 := googleManager(t, s2, transport, secrets.Options{})
	done := make(chan error, 1)
	go func() {
		token, err := m1.Token(ctx)
		if err == nil && token != "new-access" {
			err = errors.New("wrong token")
		}
		done <- err
	}()
	select {
	case <-entered:
	case err := <-done:
		t.Fatalf("refresh worker exited before token endpoint: %v", err)
	case <-ctx.Done():
		t.Fatal("waiting for token endpoint:", ctx.Err())
	}
	if _, err := m2.Token(ctx); !errors.Is(err, ErrBusy) {
		t.Fatal("concurrent refresh", err)
	}
	if err := m2.Disconnect(ctx); !errors.Is(err, ErrBusy) {
		t.Fatal("concurrent disconnect", err)
	}
	close(release)
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-ctx.Done():
		t.Fatal("waiting for refresh worker:", ctx.Err())
	}
	if calls.Load() != 1 || identities.Load() != 1 {
		t.Fatalf("refresh requests: token=%d UserInfo=%d", calls.Load(), identities.Load())
	}
	snapshot, err := s.(secrets.RequestCredentials).CredentialSnapshot(ctx, googleTestKey)
	if err != nil || !strings.Contains(snapshot.Payload, "rotated-refresh") {
		t.Fatal("rotation not persisted", err)
	}
	if err := s2.(secrets.Coordinated).SetAtRevision(ctx, googleTestKey, initial, googlePayload(false)); !errors.Is(err, ErrStale) {
		t.Fatal("stale publication", err)
	}
	if token, err := m2.Token(ctx); err != nil || token != "new-access" {
		t.Fatal(token, err)
	}
	if err := m2.Disconnect(ctx); !errors.Is(err, googleworkspace.ErrRevocation) {
		t.Fatal("remote failure lost", err)
	}
	if err := s.(secrets.RequestCredentials).AdmitAttempt(ctx, googleTestKey, snapshot.Revision); !errors.Is(err, ErrStale) {
		t.Fatal("admitted after logout", err)
	}
	if _, err := m1.Token(ctx); !errors.Is(err, googleworkspace.ErrLoginRequired) {
		t.Fatal(err)
	}
	if err := m1.Disconnect(ctx); err != nil {
		t.Fatal("absent disconnect", err)
	}
	if err := s.(secrets.Coordinated).SetAtRevision(ctx, googleTestKey, snapshot.Revision, googlePayload(false)); !errors.Is(err, ErrStale) {
		t.Fatal("resurrected logout", err)
	}
	raw, _ := native.Get(googleTestKey)
	r, err := decodeRecord(raw)
	if err != nil || r.Payload != "" || r.State != "logged-out" {
		t.Fatal("retained secrets", err)
	}
}

type googleFailStore struct {
	secrets.Store
	fail atomic.Bool
}

func (s *googleFailStore) Set(k, v string) error {
	if s.fail.Load() {
		return errors.New("write failed")
	}
	return s.Store.Set(k, v)
}
func TestGoogleRefreshFailureCancellationAndPolicy(t *testing.T) {
	for _, mode := range []string{"persist", "cancel", "readonly"} {
		t.Run(mode, func(t *testing.T) {
			native := &googleFailStore{Store: secrets.NewMemory()}
			s := googleOpen(t, native, googleRoot(t), secrets.Options{})
			if err := s.Set(googleTestKey, googlePayload(true)); err != nil {
				t.Fatal(err)
			}
			before, _ := native.Get(googleTestKey)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			var calls atomic.Int32
			m := googleManager(t, s, func(r *http.Request) (*http.Response, error) {
				switch r.URL.String() {
				case googleTestUserInfoURL:
					return googleUserInfo(r, "never-return")
				case "https://oauth2.googleapis.com/token":
					calls.Add(1)
				default:
					return nil, errors.New("unexpected Google endpoint")
				}
				if mode == "persist" {
					native.fail.Store(true)
				}
				if mode == "cancel" {
					cancel()
				}
				return googleResponse(200, `{"access_token":"never-return","refresh_token":"rotated","token_type":"Bearer","expires_in":3600}`), nil
			}, secrets.Options{ReadOnly: mode == "readonly"})
			token, err := m.Token(ctx)
			if err == nil || token != "" {
				t.Fatal("returned uncommitted token", token, err)
			}
			after, _ := native.Get(googleTestKey)
			if after != before {
				t.Fatal("published failed refresh")
			}
			if mode == "readonly" && (calls.Load() != 0 || !errors.Is(err, secrets.ErrReadOnly)) {
				t.Fatal(calls.Load(), err)
			}
			if mode == "cancel" && !errors.Is(err, context.Canceled) {
				t.Fatal(err)
			}
		})
	}
}

// googleProcessNative is a test-only secrets mock using synthetic credentials.
// It reuses the process test's atomic file fixture, never a real native store.
type googleProcessNative struct{ processRecordBackend }

func (s googleProcessNative) Get(k string) (string, error) {
	if k != googleTestKey {
		return "", ErrCoordination
	}
	return s.Read(processIdentity)
}
func (s googleProcessNative) Set(k, v string) error {
	if k != googleTestKey {
		return ErrCoordination
	}
	return s.Replace(processIdentity, v)
}
func (s googleProcessNative) Delete(string) error     { return errors.New("unexpected physical deletion") }
func (s googleProcessNative) List() ([]string, error) { return []string{googleTestKey}, nil }

func TestGoogleProcessHelper(t *testing.T) {
	mode := os.Getenv("CERCANO_GOOGLE_TEST_MODE")
	if mode == "" {
		return
	}
	ctx := context.Background()
	native := googleProcessNative{processRecordBackend{os.Getenv("CERCANO_GOOGLE_TEST_DIR")}}
	s, err := newGoogleStore(ctx, native, "test", os.Getenv("CERCANO_GOOGLE_TEST_ROOT"), secrets.Options{})
	if mode == "busy" {
		if !errors.Is(err, ErrBusy) {
			t.Fatal("bootstrap exclusion", err)
		}
		return
	}
	if err != nil {
		t.Fatal(err)
	}
	expected := os.Getenv("CERCANO_GOOGLE_TEST_REVISION")
	switch mode {
	case "init":
	case "stale-publish":
		err = s.(secrets.Coordinated).SetAtRevision(ctx, googleTestKey, expected, googlePayload(false))
		if !errors.Is(err, ErrStale) {
			t.Fatal("stale process publication", err)
		}
	case "stale-refresh":
		_, err = s.(secrets.SnapshotRefresher).RefreshSnapshot(ctx, googleTestKey, expected, func(context.Context, string) (string, error) {
			t.Fatal("stale process reached issuer")
			return "", nil
		})
		if !errors.Is(err, ErrStale) {
			t.Fatal("stale process refresh", err)
		}
	case "stale-admit":
		err = s.(secrets.RequestCredentials).AdmitAttempt(ctx, googleTestKey, expected)
		if !errors.Is(err, ErrStale) {
			t.Fatal("stale process admission", err)
		}
	default:
		t.Fatal("unknown test mode")
	}
}

func TestGoogleProcessBootstrapAndFencing(t *testing.T) {
	ctx := context.Background()
	dir, root := googleRoot(t), googleRoot(t)
	native := googleProcessNative{processRecordBackend{dir}}
	run := func(mode, revision string) {
		t.Helper()
		childCtx, cancel := context.WithTimeout(ctx, 20*time.Second)
		defer cancel()
		cmd := exec.CommandContext(childCtx, os.Args[0], "-test.run=^TestGoogleProcessHelper$", "-test.count=1")
		cmd.Env = append(os.Environ(), "CERCANO_GOOGLE_TEST_MODE="+mode, "CERCANO_GOOGLE_TEST_DIR="+dir, "CERCANO_GOOGLE_TEST_ROOT="+root, "CERCANO_GOOGLE_TEST_REVISION="+revision)
		if out, err := cmd.CombinedOutput(); err != nil {
			t.Fatalf("child %s: %v\n%s", mode, err, out)
		}
	}
	coordinator, err := NewCoordinatedStore(googleBackend{native, googleTestKey}, root)
	if err != nil {
		t.Fatal(err)
	}
	unlock, err := coordinator.lock(ctx, googleTestKey)
	if err != nil {
		t.Fatal(err)
	}
	run("busy", "")
	if _, err := native.Get(googleTestKey); !errors.Is(err, fs.ErrNotExist) {
		t.Fatal("bootstrap wrote without lock", err)
	}
	unlock()
	run("init", "")
	s := googleOpen(t, native, root, secrets.Options{})
	before, _ := native.Get(googleTestKey)
	run("init", "")
	after, _ := native.Get(googleTestKey)
	if before != after {
		t.Fatal("process reinitialized marker")
	}
	if err := s.Set(googleTestKey, googlePayload(true)); err != nil {
		t.Fatal(err)
	}
	rev, err := s.(secrets.Coordinated).CredentialRevision(ctx, googleTestKey)
	if err != nil {
		t.Fatal(err)
	}
	if err := s.(secrets.RevisionDeleter).DeleteAtRevision(ctx, googleTestKey, rev); err != nil {
		t.Fatal(err)
	}
	run("stale-publish", rev)
	run("stale-refresh", rev)
	run("stale-admit", rev)
}

// Cancellation during an existing-record read must not hand out a live adapter.
type googleCancelReadStore struct {
	secrets.Store
	cancel context.CancelFunc
}

func (s googleCancelReadStore) Get(k string) (string, error) {
	s.cancel()
	return s.Store.Get(k)
}
func TestGoogleBootstrapCancellationAndSymlink(t *testing.T) {
	native := secrets.NewMemory()
	root := googleRoot(t)
	googleOpen(t, native, root, secrets.Options{})
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	if _, err := newGoogleStore(ctx, googleCancelReadStore{native, cancel}, "test", root, secrets.Options{}); !errors.Is(err, context.Canceled) {
		t.Fatal("canceled bootstrap returned adapter", err)
	}
	// This path is rejected before any native keychain is opened.
	if _, err := OpenGoogleStore(ctx, "test", secrets.Options{}); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	if _, err := OpenGoogleStore(context.Background(), " ", secrets.Options{}); !errors.Is(err, ErrCoordination) {
		t.Fatal(err)
	}
	link := filepath.Join(googleRoot(t), "linked-root")
	if err := os.Symlink(root, link); err != nil {
		t.Fatal(err)
	}
	if _, err := newGoogleStore(context.Background(), native, "test", link, secrets.Options{}); !errors.Is(err, ErrCoordination) {
		t.Fatal("accepted symlink root", err)
	}
}
func TestGoogleReadOnlyAdmissionAndEmptyPublicationRevision(t *testing.T) {
	ctx := context.Background()
	native := secrets.NewMemory()
	root := googleRoot(t)
	s := googleOpen(t, native, root, secrets.Options{})
	if err := s.Set(googleTestKey, googlePayload(false)); err != nil {
		t.Fatal(err)
	}
	before, _ := native.Get(googleTestKey)
	if err := s.(secrets.Coordinated).SetAtRevision(ctx, googleTestKey, "", googlePayload(true)); !errors.Is(err, ErrStale) {
		t.Fatal(err)
	}
	if after, _ := native.Get(googleTestKey); after != before {
		t.Fatal("empty revision mutated credential")
	}
	readOnly := googleOpen(t, native, root, secrets.Options{ReadOnly: true})
	m := googleManager(t, readOnly, func(*http.Request) (*http.Response, error) {
		t.Fatal("unexpected issuer request")
		return nil, errors.New("unexpected issuer request")
	}, secrets.Options{ReadOnly: true})
	if token, err := m.Token(ctx); err != nil || token != "old-access" {
		t.Fatal(token, err)
	}
	if err := m.Disconnect(ctx); !errors.Is(err, secrets.ErrReadOnly) {
		t.Fatal(err)
	}
}
