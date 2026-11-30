package googleworkspace

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
)

func packagedRejectFixture(t *testing.T, f *packagedFixture) {
	t.Helper()
	f.anchor(t) // Every malformed manifest is coherent and independently reanchored.
	if r, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err == nil || r != nil {
		t.Fatal("accepted coherently anchored malformed package")
	}
}

func TestPackagedNamespaceRegressions(t *testing.T) {
	for _, name := range []string{"unexpected.py", "bundle_verify/__init__.py", "BUNDLE_VERIFY/__init__.py", "bundle_verify.so", "bundle_verify.py/child", "entry/__init__.py", "Launch", "runtime-extra/file", "Runtime/extra"} {
		t.Run(name, func(t *testing.T) {
			f := newPackagedFixture(t)
			// A required file cannot simultaneously be a directory on disk; test that
			// directory form independently below.
			if strings.HasPrefix(name, "bundle_verify.py/") {
				if err := os.Remove(filepath.Join(f.spec.BundleRoot, "bundle_verify.py")); err != nil {
					t.Fatal(err)
				}
				delete(f.members, "bundle_verify.py")
			}
			f.add(t, name, []byte("never executed"), 0644)
			packagedRejectFixture(t, f)
		})
	}
	for _, name := range []string{"empty", "bundle_verify", "BUNDLE_VERIFY", "bundle_verify.so", "bundle_verify.py", "entry.py", "launch", "bundle-manifest.json", "Runtime"} {
		t.Run("directory/"+name, func(t *testing.T) {
			f := newPackagedFixture(t)
			p := filepath.Join(f.spec.BundleRoot, name)
			if name == "Runtime" {
				if err := os.Rename(filepath.Join(f.spec.BundleRoot, "runtime"), p); err != nil {
					t.Fatal(err)
				}
				if r, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err == nil || r != nil {
					t.Fatal("accepted case-variant artifact directory")
				}
				return
			}
			// Keep the complete valid manifest/inventory where possible. In particular
			// an empty bundle_verify package/namespace directory must fail by itself.
			if _, err := os.Lstat(p); err == nil {
				if err := os.Remove(p); err != nil {
					t.Fatal(err)
				}
			}
			if err := os.Mkdir(p, 0755); err != nil {
				t.Fatal(err)
			}
			if r, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err == nil || r != nil {
				t.Fatal("accepted bootstrap/root directory variant")
			}
		})
	}
}

func TestPackagedSchemaRegressions(t *testing.T) {
	// Test exact spelling, cardinality and JSON types for every required key,
	// not just those previously reproduced by the independent reviewer.
	paths := [][]string{{}, {"artifacts", "runtime"}, {"artifacts", "dependencies"}, {"artifacts", "source"}, {"distribution"}, {"member"}}
	for _, path := range paths {
		for _, mutation := range []string{"case", "case alongside", "missing", "extra", "null", "wrong type"} {
			f := newPackagedFixture(t)
			raw, err := json.Marshal(f.manifest)
			if err != nil {
				t.Fatal(err)
			}
			var top map[string]any
			if err := json.Unmarshal(raw, &top); err != nil {
				t.Fatal(err)
			}
			obj := top
			switch {
			case len(path) == 2:
				obj = top["artifacts"].(map[string]any)[path[1]].(map[string]any)
			case len(path) == 1 && path[0] == "distribution":
				obj = top["distributions"].([]any)[0].(map[string]any)
			case len(path) == 1:
				obj = top["members"].(map[string]any)["launch"].(map[string]any)
			}
			for key := range obj {
				t.Run(strings.Join(path, "/")+"/"+mutation+"/"+key, func(t *testing.T) {
					// Each subtest starts from an independent JSON copy and fresh filesystem.
					fixture := newPackagedFixture(t)
					var clone map[string]any
					if err := json.Unmarshal(raw, &clone); err != nil {
						t.Fatal(err)
					}
					target := clone
					switch {
					case len(path) == 2:
						target = clone["artifacts"].(map[string]any)[path[1]].(map[string]any)
					case len(path) == 1 && path[0] == "distribution":
						target = clone["distributions"].([]any)[0].(map[string]any)
					case len(path) == 1:
						target = clone["members"].(map[string]any)["launch"].(map[string]any)
					}
					switch mutation {
					case "case":
						target[strings.ToUpper(key)] = target[key]
						delete(target, key)
					case "case alongside":
						target[strings.ToUpper(key)] = target[key]
					case "missing":
						delete(target, key)
					case "extra":
						target["unknown"] = true
					case "null":
						target[key] = nil
					case "wrong type":
						target[key] = false
					}
					fixture.manifest = clone
					packagedRejectFixture(t, fixture)
				})
			}
		}
	}
}

func TestPackagedProvenanceRegressions(t *testing.T) {
	for _, raw := range []string{`null`, `false`, `0`, `-0.0`, `0e99`, `1e-9999`, `""`, `[]`, `{}`, `{ }`, `[ ]`} {
		t.Run(raw, func(t *testing.T) {
			f := newPackagedFixture(t)
			f.manifest["artifacts"].(map[string]any)["runtime"].(map[string]any)["provenance"] = json.RawMessage(raw)
			packagedRejectFixture(t, f)
		})
	}
	for _, raw := range []string{`true`, `1`, `-1`, `1e9999`, `" "`, `[false]`, `{"extension":null}`} {
		t.Run("nonempty/"+raw, func(t *testing.T) {
			f := newPackagedFixture(t)
			f.manifest["artifacts"].(map[string]any)["runtime"].(map[string]any)["provenance"] = json.RawMessage(raw)
			f.anchor(t)
			if _, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err != nil {
				t.Fatal(err)
			}
		})
	}
}

// Producer metadata is optional for bundle.py's minimal lock, but real_bundle.py
// emits all four fields, including JSON nulls from email metadata.get(). Each
// admission/rejection uses a complete freshly anchored on-disk fixture.
func TestPackagedProducerDistribution(t *testing.T) {
	fields := []string{"license_expression", "license_header", "license_gap", "wheel_sha256"}
	values := []any{nil, "Apache-2.0", false, strings.Repeat("a", 64)}
	for mask := 0; mask < 16; mask++ {
		f := newPackagedFixture(t)
		d := f.manifest["distributions"].([]any)[0].(map[string]any)
		for i, k := range fields {
			if mask&(1<<i) != 0 {
				d[k] = values[i]
			}
		}
		f.anchor(t)
		if _, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err != nil {
			t.Fatalf("producer field mask %d rejected: %v", mask, err)
		}
	}
	for _, k := range fields {
		invalid := []any{1, []any{}, map[string]any{}}
		switch k {
		case "license_expression", "license_header":
			invalid = append(invalid, false)
		case "license_gap":
			invalid = append(invalid, nil, "false")
		case "wheel_sha256":
			invalid = append(invalid, nil, false, "", strings.Repeat("A", 64), strings.Repeat("a", 63))
		}
		for _, v := range invalid {
			t.Run(k+"/invalid", func(t *testing.T) {
				f := newPackagedFixture(t)
				d := f.manifest["distributions"].([]any)[0].(map[string]any)
				for i, key := range fields {
					d[key] = values[i]
				}
				d[k] = v
				packagedRejectFixture(t, f)
			})
		}
		for _, alongside := range []bool{false, true} {
			t.Run(k+"/case", func(t *testing.T) {
				f := newPackagedFixture(t)
				d := f.manifest["distributions"].([]any)[0].(map[string]any)
				for i, key := range fields {
					d[key] = values[i]
				}
				d[strings.ToUpper(k)] = d[k]
				if !alongside {
					delete(d, k)
				}
				packagedRejectFixture(t, f)
			})
		}
	}
	for _, v := range []any{nil, "", "MIT"} {
		f := newPackagedFixture(t)
		d := f.manifest["distributions"].([]any)[0].(map[string]any)
		for i, k := range fields {
			d[k] = values[i]
		}
		d["license_header"] = v
		d["license_expression"] = v
		d["license_gap"] = true
		f.anchor(t)
		if _, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err != nil {
			t.Fatal(err)
		}
	}
	f := newPackagedFixture(t)
	d := f.manifest["distributions"].([]any)[0].(map[string]any)
	for i, k := range fields {
		d[k] = values[i]
	}
	d["unknown"] = true
	packagedRejectFixture(t, f)
}
