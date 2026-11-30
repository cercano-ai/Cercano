package googleworkspace

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
)

type packagedFixture struct {
	spec     PackagedPrivateToolRuntimeSpec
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
	f := &packagedFixture{spec: PackagedPrivateToolRuntimeSpec{BundleRoot: root, AuthorityRoot: authority, ToolScopes: map[string][]string{"tool": {"scope"}}}, members: map[string]packagedMember{}}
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

type packagedTestTool struct {
	agenttools.Tool
	name string
}

func (p packagedTestTool) Name() string { return p.name }

func TestPackagedRuntimeValidAndIsolation(t *testing.T) {
	f := newPackagedFixture(t)
	registry := agenttools.NewRegistry()
	registry.MustRegister(packagedTestTool{name: "existing"})
	if e := registry.RegisterAlias("alias", "existing"); e != nil {
		t.Fatal(e)
	}
	r, e := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, registry)
	if e != nil {
		t.Fatal(e)
	}
	if r.Root != f.spec.AuthorityRoot || r.Executable != filepath.Join(f.spec.BundleRoot, "launch") || len(r.Args) != 0 || r.Registry == registry {
		t.Fatalf("incorrect runtime: %+v", r)
	}
	registry.Unregister("existing")
	registry.MustRegister(packagedTestTool{name: "late"})
	if _, ok := r.Registry.Get("alias"); !ok {
		t.Fatal("registry alias not copied")
	}
	if _, ok := r.Registry.Get("existing"); !ok {
		t.Fatal("registry membership mutated")
	}
	if _, ok := r.Registry.Get("late"); ok {
		t.Fatal("caller registration escaped")
	}
	f.spec.ToolScopes["tool"][0] = "changed"
	f.spec.ToolScopes["other"] = []string{"extra"}
	delete(f.spec.ToolScopes, "tool")
	if len(r.ToolScopes) != 1 || r.ToolScopes["tool"][0] != "scope" {
		t.Fatal("caller mutation escaped")
	}
	// Safe empty artifact directories, unlike root/startup/policy directories, are not inventoried.
	if e := os.Mkdir(filepath.Join(f.spec.BundleRoot, "source/empty"), 0755); e != nil {
		t.Fatal(e)
	}
	f.spec.ToolScopes = r.ToolScopes
	if _, e = BuildPackagedPrivateToolRuntime(context.Background(), f.spec, registry); e != nil {
		t.Fatal(e)
	}
}
func TestPackagedRuntimeRejects(t *testing.T) {
	cases := map[string]func(*testing.T, *packagedFixture){
		"zero anchor":  func(t *testing.T, f *packagedFixture) { f.spec.ManifestSHA256 = [32]byte{} },
		"wrong anchor": func(t *testing.T, f *packagedFixture) { f.spec.ManifestSHA256[0] ^= 1 },
		"rewritten unretained manifest": func(t *testing.T, f *packagedFixture) {
			old := f.spec.ManifestSHA256
			f.manifest["scope"] = "rewritten"
			f.anchor(t)
			f.spec.ManifestSHA256 = old
		},
		"rewritten launcher and hashes": func(t *testing.T, f *packagedFixture) {
			f.add(t, "launch", []byte("#!/bin/sh\nexit 0\n"), 0755)
			f.anchor(t)
		},
		"rewritten entry and hashes": func(t *testing.T, f *packagedFixture) {
			f.add(t, "entry.py", []byte("print('bad')"), 0644)
			f.anchor(t)
		},
		"changed bytes": func(t *testing.T, f *packagedFixture) {
			packagedTestWrite(t, f.spec.BundleRoot, "bundle_verify.py", []byte("changed"), 0644)
		},
		"extra": func(t *testing.T, f *packagedFixture) {
			packagedTestWrite(t, f.spec.BundleRoot, "extra", []byte("x"), 0644)
		},
		"missing": func(t *testing.T, f *packagedFixture) {
			if e := os.Remove(filepath.Join(f.spec.BundleRoot, "bundle_verify.py")); e != nil {
				t.Fatal(e)
			}
		},
		"mode": func(t *testing.T, f *packagedFixture) {
			if e := os.Chmod(filepath.Join(f.spec.BundleRoot, "launch"), 0644); e != nil {
				t.Fatal(e)
			}
		},
		"privileged": func(t *testing.T, f *packagedFixture) {
			if e := os.Chmod(filepath.Join(f.spec.BundleRoot, "launch"), 0755|os.ModeSetuid); e != nil {
				t.Fatal(e)
			}
		},
		"platform": func(t *testing.T, f *packagedFixture) { f.manifest["platform"] = "linux-arm64"; f.anchor(t) },
		"schema":   func(t *testing.T, f *packagedFixture) { f.manifest["schema"] = 2; f.anchor(t) },
		"python":   func(t *testing.T, f *packagedFixture) { f.manifest["python"] = "3.13.10"; f.anchor(t) },
		"upstream": func(t *testing.T, f *packagedFixture) { f.manifest["upstream"] = "other"; f.anchor(t) },
		"relative": func(t *testing.T, f *packagedFixture) { f.spec.BundleRoot = "bundle" },
		"overlap":  func(t *testing.T, f *packagedFixture) { f.spec.AuthorityRoot = f.spec.BundleRoot },
		"authority mode": func(t *testing.T, f *packagedFixture) {
			if e := os.Chmod(f.spec.AuthorityRoot, 0755); e != nil {
				t.Fatal(e)
			}
		},
		"bundle writable": func(t *testing.T, f *packagedFixture) {
			if e := os.Chmod(f.spec.BundleRoot, 0777); e != nil {
				t.Fatal(e)
			}
		},
		"empty scopes":    func(t *testing.T, f *packagedFixture) { f.spec.ToolScopes = nil },
		"empty scope":     func(t *testing.T, f *packagedFixture) { f.spec.ToolScopes["tool"] = []string{""} },
		"duplicate scope": func(t *testing.T, f *packagedFixture) { f.spec.ToolScopes["tool"] = []string{"scope", "scope"} },
		"symlink": func(t *testing.T, f *packagedFixture) {
			if e := os.Symlink("launch", filepath.Join(f.spec.BundleRoot, "alias")); e != nil {
				t.Fatal(e)
			}
		},
		"linked root": func(t *testing.T, f *packagedFixture) {
			p := f.spec.BundleRoot + "-link"
			if e := os.Symlink(f.spec.BundleRoot, p); e != nil {
				t.Fatal(e)
			}
			f.spec.BundleRoot = p
		},
		"hardlink": func(t *testing.T, f *packagedFixture) {
			if e := os.Link(filepath.Join(f.spec.BundleRoot, "launch"), filepath.Join(f.spec.BundleRoot, "alias")); e != nil {
				t.Fatal(e)
			}
		},
		"case prefix alias": func(t *testing.T, f *packagedFixture) { f.add(t, "Dependencies/extra", []byte("x"), 0644); f.anchor(t) },
		"traversal manifest": func(t *testing.T, f *packagedFixture) {
			f.members["../evil"] = packagedMember{strings.Repeat("a", 64), 0644}
			f.anchor(t)
		},
		"unknown member field": func(t *testing.T, f *packagedFixture) {
			b, _ := os.ReadFile(filepath.Join(f.spec.BundleRoot, packagedManifest))
			b = []byte(strings.Replace(string(b), `"mode":`, `"unknown":true,"mode":`, 1))
			packagedTestWrite(t, f.spec.BundleRoot, packagedManifest, b, 0644)
			f.spec.ManifestSHA256 = sha256.Sum256(b)
		},
		"duplicate key": func(t *testing.T, f *packagedFixture) {
			b, _ := os.ReadFile(filepath.Join(f.spec.BundleRoot, packagedManifest))
			b = append([]byte(`{"schema":1,`), b[1:]...)
			packagedTestWrite(t, f.spec.BundleRoot, packagedManifest, b, 0644)
			f.spec.ManifestSHA256 = sha256.Sum256(b)
		},
	}
	for _, name := range []string{"dependencies/sitecustomize.py", "runtime/usercustomize.so", "source/.git", "runtime/pyvenv.cfg", "dependencies/x.pth", "runtime/__pycache__", "dependencies/cercano_bundle_policy", "source/CERCANO_BUNDLE_POLICY.py", "source/cercano_bundle_policy.py"} {
		n := name
		cases["excluded empty dir "+n] = func(t *testing.T, f *packagedFixture) {
			p := filepath.Join(f.spec.BundleRoot, n)
			if strings.EqualFold(n, "source/cercano_bundle_policy.py") {
				if e := os.Remove(p); e != nil {
					t.Fatal(e)
				}
			}
			if e := os.MkdirAll(p, 0755); e != nil {
				t.Fatal(e)
			}
		}
	}
	for name, alter := range cases {
		t.Run(name, func(t *testing.T) {
			f := newPackagedFixture(t)
			alter(t, f)
			r, e := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry())
			if e == nil || r != nil {
				t.Fatal("accepted invalid fixture")
			}
		})
	}
}
func TestPackagedRuntimeCancellationAndRegistry(t *testing.T) {
	f := newPackagedFixture(t)
	if r, e := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, nil); e == nil || r != nil {
		t.Fatal("nil registry")
	}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if r, e := BuildPackagedPrivateToolRuntime(ctx, f.spec, agenttools.NewRegistry()); e != context.Canceled || r != nil {
		t.Fatal("cancellation")
	}
}
func TestPackagedSpecialFile(t *testing.T) {
	f := newPackagedFixture(t)
	// Unix sockets have a short path limit: use a short, independently protected temporary directory.
	dir, e := os.MkdirTemp("/tmp", "gw-")
	if e != nil {
		t.Fatal(e)
	}
	defer os.RemoveAll(dir)
	dir, e = filepath.EvalSymlinks(dir)
	if e != nil {
		t.Fatal(e)
	}
	l, e := net.Listen("unix", filepath.Join(dir, "socket"))
	if e != nil {
		t.Fatal(e)
	}
	defer l.Close()
	if e = os.Rename(filepath.Join(dir, "socket"), filepath.Join(f.spec.BundleRoot, "socket")); e != nil {
		t.Fatal(e)
	}
	if r, e := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); e == nil || r != nil {
		t.Fatal("special member accepted")
	}
}

func TestPackagedJSONStrict(t *testing.T) {
	for _, s := range []string{`{"a":{"x":1,"x":2}}`, `{"a":1,"\u0061":2}`, `{} {}`, `{"a":`, "{\"x\":\"\xff\"}"} {
		if packagedJSON([]byte(s)) {
			t.Fatalf("accepted %q", s)
		}
	}
	if !packagedJSON([]byte(`{"a":[1,true,null,{"x":"y"}]}`)) {
		t.Fatal("valid JSON rejected")
	}
}
func TestPackagedUnsupportedHost(t *testing.T) {
	if runtime.GOOS == "darwin" && runtime.GOARCH == "arm64" {
		t.Skip("supported host")
	}
	if r, e := BuildPackagedPrivateToolRuntime(context.Background(), PackagedPrivateToolRuntimeSpec{}, agenttools.NewRegistry()); e == nil || r != nil {
		t.Fatal("unsupported host accepted")
	}
}

func TestPackagedRootCaseAlias(t *testing.T) {
	f := newPackagedFixture(t)
	alias := filepath.Join(filepath.Dir(f.spec.BundleRoot), "BUNDLE")
	a, e := os.Stat(alias)
	if os.IsNotExist(e) {
		t.Skip("case-sensitive volume")
	}
	if e != nil {
		t.Fatal(e)
	}
	b, e := os.Stat(f.spec.BundleRoot)
	if e != nil {
		t.Fatal(e)
	}
	if !os.SameFile(a, b) {
		t.Fatal("fixture alias is not same directory")
	}
	f.spec.AuthorityRoot = alias
	r, e := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry())
	if e == nil || r != nil {
		t.Fatal("case alias accepted as distinct authority")
	}
}

func TestPackagedUnsafeAncestor(t *testing.T) {
	f := newPackagedFixture(t)
	parent := filepath.Dir(f.spec.BundleRoot)
	if e := os.Chmod(parent, 0777); e != nil {
		t.Fatal(e)
	}
	defer os.Chmod(parent, 0700)
	r, e := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry())
	if e == nil || r != nil {
		t.Fatal("writable installation ancestor accepted")
	}
}
