package slash

import (
	"os"

	"cercano/source/server/pkg/devmode"
)

// RegisterDev wires /d (alias /dev) — development mode: point the session's
// working directory at the Cercano repo and prime the agent to work on its
// own codebase. Repo resolution order: explicit argument, walk up from the
// current directory, then the CERCANO_REPO environment variable (which the
// generated dev launcher exports).
func RegisterDev(r *Registry) {
	r.Register(Command{
		Name:    "d",
		Aliases: []string{"dev"},
		Help:    "Development mode — work on the Cercano codebase itself. Usage: /d [repo-path]",
		Handler: func(args []string) Result {
			explicit := ""
			if len(args) > 0 {
				explicit = args[0]
			}
			cwd, _ := os.Getwd()
			repo, err := ResolveDevRepo(explicit, cwd, os.Getenv("CERCANO_REPO"))
			if err != nil {
				return Result{Kind: ResultText, Text: "dev mode: " + err.Error()}
			}
			return Result{Kind: ResultDevMode, WorkDir: repo}
		},
	})
}

// IsCercanoRepo reports whether dir is the root of a Cercano checkout.
func IsCercanoRepo(dir string) bool {
	return devmode.IsCercanoRepo(dir)
}

// ResolveDevRepo resolves the Cercano repo root for /d.
func ResolveDevRepo(explicit, cwd, env string) (string, error) {
	return devmode.ResolveDevRepo(explicit, cwd, env)
}

// DevKickoff returns the first prompt sent on entering dev mode.
func DevKickoff(repo string) string {
	return devmode.DevKickoff(repo)
}
