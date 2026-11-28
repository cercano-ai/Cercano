package server

import (
	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/pkg/config"
	"context"
	"fmt"
)

// InitializeGoogle is startup-only, before serving. One retained lifecycle owns
// the Google-only coordinated store and manager; no RPC creates managers.
func (s *Server) InitializeGoogle(ctx context.Context, cfg config.Config, deps googleworkspace.LifecycleDependencies) error {
	if s.googleLifecycle != nil {
		return fmt.Errorf("Google lifecycle already initialized")
	}
	if s.workFenced.Load() {
		return googleworkspace.ErrStopped
	}
	s.googleLifecycle = googleworkspace.NewLifecycle(ctx, cfg.GoogleWorkspace, cfg.GoogleSecretsOptions(), deps)
	return nil
}

// GoogleLifecycle is a credential-free, internal connection/status API for a
// future authenticated local RPC/UI adapter. It is not an RPC registration.
func (s *Server) GoogleLifecycle() *googleworkspace.Lifecycle { return s.googleLifecycle }
