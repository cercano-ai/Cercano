//go:build darwin || linux

package credentials

import (
	"context"
	"errors"
	"net/http"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/secrets"
)

// Hold only after the actual coordinated refresh has committed and unlocked.
// This is the legal gap in which another owner can disconnect before admission.
type googleRefreshReturnBarrier struct {
	*googleStore
	committed chan secrets.CredentialSnapshot
	release   chan struct{}
}

func (s *googleRefreshReturnBarrier) RefreshSnapshot(ctx context.Context, k, r string, issue func(context.Context, string) (string, error)) (secrets.CredentialSnapshot, error) {
	snapshot, err := s.googleStore.RefreshSnapshot(ctx, k, r, issue)
	if err != nil {
		return snapshot, err
	}
	s.committed <- snapshot
	select {
	case <-s.release:
		return snapshot, nil
	case <-ctx.Done():
		return secrets.CredentialSnapshot{}, ctx.Err()
	}
}

func TestGoogleConcurrencyClosure(t *testing.T) {
	for _, mode := range []string{"cancel", "disconnect", "reconnect"} {
		t.Run(mode, func(t *testing.T) {
			ctx, stop := context.WithTimeout(context.Background(), 5*time.Second)
			defer stop()
			refreshCtx, cancel := context.WithCancel(ctx)
			defer cancel()
			native := secrets.NewMemory()
			root := googleRoot(t)
			base := googleOpen(t, native, root, secrets.Options{}).(*googleStore)
			other := googleOpen(t, native, root, secrets.Options{}).(*googleStore)
			if err := base.Set(googleTestKey, googlePayload(true)); err != nil {
				t.Fatal(err)
			}
			initial, err := base.CredentialSnapshot(ctx, googleTestKey)
			if err != nil {
				t.Fatal(err)
			}
			s := &googleRefreshReturnBarrier{base, make(chan secrets.CredentialSnapshot, 1), make(chan struct{})}
			entered, releaseIssuer := make(chan struct{}), make(chan struct{})
			transport := googleTransport(func(r *http.Request) (*http.Response, error) {
				switch r.URL.String() {
				case "https://oauth2.googleapis.com/token":
					close(entered)
					select {
					case <-releaseIssuer:
					case <-r.Context().Done():
						// Model an already-issued response arriving despite cancellation.
						// The manager/store must still withhold publication and export.
					}
					return googleResponse(200, `{"access_token":"late-access","refresh_token":"rotated-refresh","token_type":"Bearer","expires_in":3600}`), nil
				case googleTestUserInfoURL:
					return googleUserInfo(r, "late-access")
				case "https://oauth2.googleapis.com/revoke":
					return googleResponse(200, ""), nil
				default:
					return nil, errors.New("unexpected endpoint")
				}
			})
			m := googleManager(t, s, transport, secrets.Options{})
			peer := googleManager(t, other, transport, secrets.Options{})
			type result struct {
				token string
				err   error
			}
			done := make(chan result, 1)
			go func() { token, err := m.Token(refreshCtx); done <- result{token, err} }()
			joined := false
			defer func() {
				cancel()
				if !joined {
					select {
					case <-done:
					case <-time.After(2 * time.Second):
						t.Error("refresh cleanup did not join")
					}
				}
			}()
			select {
			case <-entered:
			case <-ctx.Done():
				t.Fatal("issuer barrier timeout")
			}
			if err := peer.Disconnect(ctx); !errors.Is(err, ErrBusy) {
				t.Fatalf("disconnect overtook held refresh: %v", err)
			}
			if mode == "cancel" {
				cancel()
			} else {
				close(releaseIssuer)
			}
			if mode != "cancel" {
				var committed secrets.CredentialSnapshot
				select {
				case committed = <-s.committed:
				case <-ctx.Done():
					t.Fatal("commit barrier timeout")
				}
				if committed.Revision == initial.Revision || !strings.Contains(committed.Payload, "rotated-refresh") {
					t.Fatal("refresh did not advance/persist rotation")
				}
				if err := peer.Disconnect(ctx); err != nil {
					t.Fatal(err)
				}
				tombstone, err := other.CredentialRevision(ctx, googleTestKey)
				if err != nil || tombstone == committed.Revision || tombstone == initial.Revision {
					t.Fatal("disconnect revision ordering", err)
				}
				if mode == "reconnect" {
					payload := strings.ReplaceAll(googlePayload(false), "old-access", "reconnected-access")
					if err := other.SetAtRevision(ctx, googleTestKey, tombstone, payload); err != nil {
						t.Fatal(err)
					}
					current, err := other.CredentialSnapshot(ctx, googleTestKey)
					if err != nil || current.Revision == tombstone || current.Revision == committed.Revision {
						t.Fatal("reconnect revision ordering", err)
					}
				}
				for _, stale := range []string{initial.Revision, committed.Revision} {
					if err := base.SetAtRevision(ctx, googleTestKey, stale, committed.Payload); !errors.Is(err, ErrStale) {
						t.Fatal("stale publication accepted", err)
					}
				}
				close(s.release)
			}
			var got result
			select {
			case got = <-done:
				joined = true
			case <-ctx.Done():
				t.Fatal("refresh join timeout")
			}
			want := error(ErrStale)
			if mode == "cancel" {
				want = context.Canceled
			}
			if got.token != "" || !errors.Is(got.err, want) {
				t.Fatalf("obsolete refresh exported token or wrong error: %v", got.err)
			}
			switch mode {
			case "cancel":
				after, err := base.CredentialSnapshot(ctx, googleTestKey)
				if err != nil || after != initial {
					t.Fatal("canceled refresh changed snapshot", err)
				}
				// Joining proves the lock is released; a real peer can now disconnect.
				if err := peer.Disconnect(ctx); err != nil {
					t.Fatal(err)
				}
			case "disconnect":
				if token, err := peer.Token(ctx); token != "" || !errors.Is(err, googleworkspace.ErrLoginRequired) {
					t.Fatal("logout resurrected", err)
				}
			case "reconnect":
				if token, err := peer.Token(ctx); err != nil || token != "reconnected-access" {
					t.Fatal("reconnect overwritten", err)
				}
			}
		})
	}
}
