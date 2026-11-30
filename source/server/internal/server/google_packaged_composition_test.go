package server

// Static synthetic bytes only: the fake interpreter is never executable code.
import (
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/googleworkspace"
	toolssvc "cercano/source/server/internal/hostsvc/tools"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"runtime"
	"strings"
	"testing"
)

const packagedManifest = "bundle-manifest.json"
const packagedLauncher = `#!/bin/sh
# Absolute invocation only; never resolve through PATH or the source checkout.
[ "$#" -eq 0 ] || exit 2
case "$0" in /*) ;; *) echo 'absolute bundle launcher path required' >&2; exit 2;; esac
root=${0%/*}
exec "$root/runtime/bin/python3.13" -I -S -B "$root/entry.py"
`
const packagedEntry = `# Static trusted bootstrap; no arguments, HTTP or environment policy selection.
import sys
from pathlib import Path
root = Path(__file__).resolve().parent
if len(sys.argv) != 1 or sys.version_info[:3] != (3, 13, 9):
    raise SystemExit("invalid pinned bootstrap")
sys.path.insert(0, str(root))
from bundle_verify import verify, initialize_mime
verify(root)
# JSON-only strict bundle: initialize pinned stdlib MIME maps before dependencies.
initialize_mime()
sys.path.pop(0)
sys.path[:0] = [str(root / "source"), str(root / "dependencies")]
from cercano_bundle_policy import POLICY
from cercano_google_strict.workspace_app import run_private_workspace
run_private_workspace(POLICY)
`

type packagedMember struct {
	SHA256 string `json:"sha256"`
	Mode   uint32 `json:"mode"`
}
type packagedFixture struct {
	spec     googleworkspace.PackagedPrivateToolRuntimeSpec
	manifest map[string]any
	members  map[string]packagedMember
}

func packagedTestWrite(t *testing.T, root, name string, data []byte, mode os.FileMode) {
	t.Helper()
	p := filepath.Join(root, name)
	if e := os.MkdirAll(filepath.Dir(p), 0755); e != nil {
		t.Fatal(e)
	}
	if e := os.WriteFile(p, data, mode); e != nil {
		t.Fatal(e)
	}
	if e := os.Chmod(p, mode); e != nil {
		t.Fatal(e)
	}
}
func newPackagedFixture(t *testing.T) *packagedFixture {
	t.Helper()
	if runtime.GOOS != "darwin" || runtime.GOARCH != "arm64" {
		t.Skip("Darwin arm64 experiment only")
	}
	base, e := filepath.EvalSymlinks(t.TempDir())
	if e != nil {
		t.Fatal(e)
	}
	root := filepath.Join(base, "bundle")
	authority := filepath.Join(base, "authority")
	for _, p := range []string{root, authority} {
		if e := os.Mkdir(p, 0700); e != nil {
			t.Fatal(e)
		}
	}
	f := &packagedFixture{spec: googleworkspace.PackagedPrivateToolRuntimeSpec{BundleRoot: root, AuthorityRoot: authority, ToolScopes: map[string][]string{"tool": {"scope"}}}, members: map[string]packagedMember{}}
	files := map[string]string{"launch": packagedLauncher, "entry.py": packagedEntry, "bundle_verify.py": "# trusted fixture, never imported\n", "runtime/bin/python3.13": "never execute this synthetic interpreter", "runtime/lib/python3.13/os.py": "# fixture", "source/cercano_bundle_policy.py": "POLICY = {}", "source/core/tool_tiers.yaml": "fixture", "dependencies/LICENSE": "fixture", "runtime/LICENSE": "fixture", "source/LICENSE": "fixture"}
	for _, n := range []string{"__init__", "workspace_app", "private_launcher", "private_admission", "upstream_strict"} {
		files["source/cercano_google_strict/"+n+".py"] = "# fixture"
	}
	for n, s := range files {
		mode := uint32(0644)
		if n == "launch" || n == "runtime/bin/python3.13" {
			mode = 0755
		}
		f.add(t, n, []byte(s), mode)
	}
	artifacts := map[string]any{}
	for _, role := range []string{"runtime", "dependencies", "source"} {
		inv := map[string]string{}
		for n, m := range f.members {
			if strings.HasPrefix(n, role+"/") {
				inv[strings.TrimPrefix(n, role+"/")] = m.SHA256
			}
		}
		artifacts[role] = map[string]any{"sha256": strings.Repeat("a", 64), "files": inv, "version": "fixture", "provenance": map[string]string{"scope": "synthetic"}, "licenses": []string{"LICENSE"}}
	}
	f.manifest = map[string]any{"schema": 1, "python": "3.13.9", "upstream": "6df4ad5a9fd1209f1e946c12cdffa64226b5f694", "platform": "darwin-arm64", "members": f.members, "artifacts": artifacts, "distributions": []any{map[string]any{"name": "fixture", "version": "1", "licenses": []string{"LICENSE"}}}}
	f.anchor(t)
	return f
}
func (f *packagedFixture) add(t *testing.T, n string, b []byte, mode uint32) {
	packagedTestWrite(t, f.spec.BundleRoot, n, b, os.FileMode(mode))
	h := sha256.Sum256(b)
	f.members[n] = packagedMember{hex.EncodeToString(h[:]), mode}
}
func (f *packagedFixture) anchor(t *testing.T) {
	t.Helper()
	b, e := json.Marshal(f.manifest)
	if e != nil {
		t.Fatal(e)
	}
	packagedTestWrite(t, f.spec.BundleRoot, packagedManifest, b, 0644)
	f.spec.ManifestSHA256 = sha256.Sum256(b)
}

func compositionServer() *Server {
	s := &Server{toolSvc: toolssvc.New(nil, nil, nil, nil)}
	s.SetToolRegistry(agenttools.NewRegistry())
	return s
}
func noGoogleEffects(t *testing.T) googleworkspace.LifecycleDependencies {
	return googleworkspace.LifecycleDependencies{
		OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
			t.Fatal("unexpected store open")
			return nil, nil
		},
		OpenBrowser: func(context.Context, string) error { t.Fatal("unexpected browser"); return nil },
	}
}
func TestPackagedCompositionNil(t *testing.T) {
	s := compositionServer()
	if err := s.InitializePackagedGoogle(context.Background(), config.Config{}, noGoogleEffects(t), nil); err != nil {
		t.Fatal(err)
	}
	if got := s.GoogleLifecycle().PrivateToolsState(); got != "setup-required" {
		t.Fatal(got)
	}
	if err := s.GoogleLifecycle().StartPrivateTools(context.Background()); !errors.Is(err, googleworkspace.ErrSetupRequired) {
		t.Fatal(err)
	}
	if err := s.Shutdown(); err != nil {
		t.Fatal(err)
	}
}
func TestPackagedCompositionStatic(t *testing.T) {
	f := newPackagedFixture(t)
	for _, invalid := range []bool{true, false} {
		t.Run(map[bool]string{true: "invalid-manifest", false: "valid-static"}[invalid], func(t *testing.T) {
			s := compositionServer()
			spec := f.spec
			if invalid {
				spec.ManifestSHA256[0] ^= 1
			}
			cfg := config.Config{GoogleWorkspace: config.GoogleWorkspaceConfig{Enabled: true, Connection: "offline", ClientID: "offline.apps.googleusercontent.com", ClientSecret: "synthetic-public-metadata", ScopesApproved: true, Scopes: []string{"openid", "email"}, Topology: "same-desktop"}}
			deps := noGoogleEffects(t)
			opens := 0
			if !invalid {
				deps.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) {
					opens++
					return nil, errors.New("fake storage unavailable")
				}
			}
			err := s.InitializePackagedGoogle(context.Background(), cfg, deps, &spec)
			if invalid {
				_, want := googleworkspace.BuildPackagedPrivateToolRuntime(context.Background(), spec, s.ToolRegistry())
				if err == nil || err != want || s.GoogleLifecycle() != nil {
					t.Fatalf("rejection not propagated: %v / %v", err, want)
				}
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			if opens != 1 {
				t.Fatalf("store seam calls: %d", opens)
			}
			l := s.GoogleLifecycle()
			if got := l.PrivateToolsState(); got != "unavailable" {
				t.Fatal(got)
			}
			// Inspect identity without exporting a runtime/accessor into the application API.
			field := reflect.ValueOf(l).Elem().FieldByName("runtime").Elem().FieldByName("Registry")
			if field.Pointer() != reflect.ValueOf(s.ToolRegistry()).Pointer() {
				t.Fatal("detached registry")
			}
			if len(s.ToolRegistry().All()) != 0 {
				t.Fatal("startup published tools")
			}
			ctx, cancel := context.WithCancel(context.Background())
			cancel()
			if err := l.StartPrivateTools(ctx); !errors.Is(err, context.Canceled) {
				t.Fatal(err)
			}
			if err := s.InitializePackagedGoogle(context.Background(), config.Config{}, noGoogleEffects(t), &spec); err == nil {
				t.Fatal("duplicate accepted")
			}
			if err := s.Shutdown(); err != nil {
				t.Fatal(err)
			}
			if err := l.StartPrivateTools(context.Background()); !errors.Is(err, googleworkspace.ErrStopped) {
				t.Fatal(err)
			}
		})
	}
}
func TestPackagedCompositionCanceledAndOverride(t *testing.T) {
	s := compositionServer()
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	spec := googleworkspace.PackagedPrivateToolRuntimeSpec{}
	if err := s.InitializePackagedGoogle(ctx, config.Config{}, noGoogleEffects(t), &spec); err != context.Canceled {
		t.Fatal(err)
	}
	deps := noGoogleEffects(t)
	deps.PrivateTools = &googleworkspace.PrivateToolRuntime{}
	if err := s.InitializePackagedGoogle(context.Background(), config.Config{}, deps, nil); err == nil {
		t.Fatal("override accepted")
	}
	s.FenceBackgroundWork()
	if err := s.InitializePackagedGoogle(context.Background(), config.Config{}, noGoogleEffects(t), &spec); err != googleworkspace.ErrStopped {
		t.Fatal(err)
	}
	if s.GoogleLifecycle() != nil {
		t.Fatal("failed startup installed lifecycle")
	}
}
