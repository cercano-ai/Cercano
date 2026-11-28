package server

import (
	"context"
	"errors"
	"testing"

	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
)

func TestGoogleStartupSetupAndShutdown(t *testing.T) {
	s := &Server{}
	if err := s.InitializeGoogle(context.Background(), config.Config{}, googleworkspace.LifecycleDependencies{
		OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
			t.Fatal("disabled startup opened native store")
			return nil, nil
		},
		OpenBrowser: func(context.Context, string) error { t.Fatal("disabled startup opened browser"); return nil },
	}); err != nil {
		t.Fatal(err)
	}
	l := s.GoogleLifecycle()
	if l == nil {
		t.Fatal("missing retained lifecycle")
	}
	if st, err := l.Status(context.Background()); err != nil || st.State != "setup-required" {
		t.Fatal(st, err)
	}
	if err := s.InitializeGoogle(context.Background(), config.Config{}, googleworkspace.LifecycleDependencies{}); err == nil {
		t.Fatal("duplicate startup accepted")
	}
	// Exercise the actual server shutdown path, not just Lifecycle.Close.
	if err := s.Shutdown(); err != nil {
		t.Fatal(err)
	}
	if _, err := l.Status(context.Background()); !errors.Is(err, googleworkspace.ErrStopped) {
		t.Fatal(err)
	}
	if err := s.Shutdown(); err != nil {
		t.Fatal(err)
	}
}

func TestGoogleServerFenceAndConfiguredStoreSeam(t *testing.T) {
	s := &Server{}
	opens := 0
	cfg := config.Config{GoogleWorkspace: config.GoogleWorkspaceConfig{Enabled: true, Connection: "offline", ClientID: "offline.apps.googleusercontent.com", ClientSecret: "public-desktop-metadata", ScopesApproved: true, Scopes: []string{"openid", "email"}, Topology: "same-desktop"}}
	if err := s.InitializeGoogle(context.Background(), cfg, googleworkspace.LifecycleDependencies{OpenStore: func(ctx context.Context, connection string, options secrets.Options) (secrets.Store, error) {
		opens++
		if ctx.Err() != nil || connection != "offline" {
			t.Fatal("configuration not passed to store")
		}
		return nil, errors.New("fake storage failure")
	}}); err != nil {
		t.Fatal(err)
	}
	l := s.GoogleLifecycle()
	for i := 0; i < 2; i++ {
		if st, err := l.Status(context.Background()); err != nil || st.State != "storage-unavailable" {
			t.Fatal(st, err)
		}
	}
	if opens != 1 {
		t.Fatal("store reopened per request", opens)
	}
	s.FenceBackgroundWork()
	if !errors.Is(l.Connect(context.Background()), googleworkspace.ErrStopped) {
		t.Fatal("fenced server admitted Google work")
	}
	s2 := &Server{}
	s2.FenceBackgroundWork()
	if err := s2.InitializeGoogle(context.Background(), cfg, googleworkspace.LifecycleDependencies{}); !errors.Is(err, googleworkspace.ErrStopped) {
		t.Fatal(err)
	}
	l.Close()
}
