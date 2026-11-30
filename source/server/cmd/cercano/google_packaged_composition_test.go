package main

// Synthetic static bundle fixture mirrors the server composition test. Nothing
// in this fixture is executable; startup must only verify, never launch it.
import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/engine"
	"cercano/source/server/internal/googleworkspace"
	mcphost "cercano/source/server/internal/mcp_host"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/server"
	"cercano/source/server/internal/toolstack"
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

// Exercise the entire startup graph, including the registry replacement by
// InstallCapabilities, not only InitializePackagedGoogle in isolation.
func TestProductionCompositionGoogleFinalRegistry(t *testing.T) {
	t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
	t.Setenv("HOME", t.TempDir())
	f := newPackagedFixture(t)
	for _, mode := range []string{"earlier-registry", "no-earlier-registry", "invalid-manifest"} {
		t.Run(mode, func(t *testing.T) {
			routing := composeProductionRouting(productionRoutingDependencies{open: &compositionRunner{name: "memory"}, classificationDisabled: true})
			store, err := conversation.Open(":memory:")
			if err != nil {
				t.Fatal(err)
			}
			defer store.Close()
			cfg := config.Defaults()
			a, loader, err := composeProductionAgent(routing, store, cfg, productionScheduling{})
			if err != nil {
				t.Fatal(err)
			}
			logs := t.TempDir()
			s := server.NewServerWithLogs(a, routing.router, routing.coordinator, nil, engine.NewEngineRegistry(), filepath.Join(logs, "routing.jsonl"), filepath.Join(logs, "failures.jsonl"))
			defer s.Shutdown()
			if err := s.SetSecrets(secrets.NewMemory()); err != nil {
				t.Fatal(err)
			}
			if err := s.SetConfigPersistence("", cfg); err != nil {
				t.Fatal(err)
			}
			perms := agent.NewStaticPermissionStore(agent.ModeStrict)
			bindProductionAgent(s, a, loader, perms, agent.NewPendingDecisions())
			var earlier *agenttools.Registry
			if mode != "no-earlier-registry" {
				earlier = agenttools.NewRegistry()
			}
			s.SetToolRegistry(earlier)
			spec := f.spec
			if mode == "invalid-manifest" {
				spec.ManifestSHA256[0] ^= 1
			}
			err = composeProductionServicesWithGoogle(context.Background(), s, a, loader, toolstack.EngineDeps{}, productionExecutionPolicy{legacy: true}, &spec)
			if mode == "invalid-manifest" {
				_, want := googleworkspace.BuildPackagedPrivateToolRuntime(context.Background(), spec, agenttools.NewRegistry())
				if err == nil || err != want || s.GoogleLifecycle() != nil {
					t.Fatalf("invalid manifest admitted: %v / %v", err, want)
				}
				if !reflect.ValueOf(s).Elem().FieldByName("watchdog").IsNil() {
					t.Fatal("rejected startup initialized watchdog")
				}
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			final := s.ToolRegistry()
			if final == nil || final == earlier || len(final.All()) == 0 {
				t.Fatal("capability registry not installed")
			}
			l := s.GoogleLifecycle()
			retained := reflect.ValueOf(l).Elem().FieldByName("runtime").Elem().FieldByName("Registry")
			if retained.Pointer() != reflect.ValueOf(final).Pointer() {
				t.Fatal("Google retained stale registry after InstallCapabilities")
			}
			// Identity is the actual tool service used by dispatch, with the production
			// permission broker still attached (not the verifier's membership snapshot).
			svc := reflect.ValueOf(s).Elem().FieldByName("toolSvc").Elem().Elem()
			if svc.FieldByName("toolRegistry").Pointer() != retained.Pointer() || svc.FieldByName("permBroker").IsNil() {
				t.Fatal("Google registry detached from permission-gated dispatch")
			}
			if l.PrivateToolsState() != "unavailable" || !reflect.ValueOf(l).Elem().FieldByName("tools").IsNil() {
				t.Fatal("startup activated private tools")
			}
			for id := range spec.ToolScopes {
				if _, ok := final.Get(mcphost.ToolName("google-private", id)); ok {
					t.Fatal("startup published private catalog")
				}
			}
			if err := s.Shutdown(); err != nil {
				t.Fatal(err)
			}
			if err := l.StartPrivateTools(context.Background()); !errors.Is(err, googleworkspace.ErrStopped) {
				t.Fatalf("shutdown did not fence Google producer: %v", err)
			}
		})
	}
}
