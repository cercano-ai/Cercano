package main

import (
	"context"
	"os/exec"
	"runtime"

	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/hostsvc/credentials"
	"cercano/source/server/internal/server"
)

// The composition root alone supplies the native coordinated Google opener.
// Disabled/incomplete config does not invoke it, launch browsers, or use HTTP.
func composeProductionGoogle(s *server.Server) error {
	return s.InitializeGoogle(context.Background(), s.ConfigSnapshot(), googleworkspace.LifecycleDependencies{
		OpenStore: credentials.OpenGoogleStore,
		OpenBrowser: func(ctx context.Context, target string) error {
			switch runtime.GOOS {
			case "darwin":
				return exec.CommandContext(ctx, "open", target).Run()
			case "windows":
				return exec.CommandContext(ctx, "rundll32", "url.dll,FileProtocolHandler", target).Run()
			default:
				return exec.CommandContext(ctx, "xdg-open", target).Run()
			}
		},
	})
}
