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

// InitializePackagedGoogle is a startup-only trusted Go composition API, before
// serving, after the final dispatch registry is installed (do not replace it).
// A nil spec preserves private-tool setup-required
// behavior. Authority, digest and scopes must come from the trusted installer,
// never config, environment, RPC or discovery. No executable is started here;
// StartPrivateTools remains a separate explicitly authorized lifecycle action.
// The caller must protect the installation for the entire lifecycle lifetime.
func (s *Server) InitializePackagedGoogle(ctx context.Context, cfg config.Config, deps googleworkspace.LifecycleDependencies, spec *googleworkspace.PackagedPrivateToolRuntimeSpec) error {
	if s.googleLifecycle != nil {
		return fmt.Errorf("Google lifecycle already initialized")
	}
	if s.workFenced.Load() {
		return googleworkspace.ErrStopped
	}
	if ctx == nil {
		return fmt.Errorf("Google composition context required")
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	if deps.PrivateTools != nil {
		return fmt.Errorf("Google packaged composition requires no runtime override")
	}
	if spec != nil {
		if s.toolSvc == nil {
			return fmt.Errorf("Google packaged composition requires dispatch registry")
		}
		// Use the exact dispatch registry, not a second registry or shared runtime.
		runtime, err := googleworkspace.BuildPackagedPrivateToolRuntime(ctx, *spec, s.ToolRegistry())
		if err != nil {
			return err
		}
		// The verifier snapshots membership for standalone callers. Lifecycle tool
		// publication must instead reach this server's actual permission-gated registry.
		runtime.Registry = s.ToolRegistry()
		deps.PrivateTools = runtime
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	return s.InitializeGoogle(ctx, cfg, deps)
}
