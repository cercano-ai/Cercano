package googleworkspace

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"unicode/utf8"

	"cercano/source/server/internal/agenttools"
)

// PackagedPrivateToolRuntimeSpec is trusted, explicit installation authority.
// ManifestSHA256 must be retained independently of the installed bundle. It is
// not an authenticity mechanism for a digest obtained from that same bundle.
// Both directories must already exist. Updates require explicit reconstruction.
type PackagedPrivateToolRuntimeSpec struct {
	BundleRoot     string
	AuthorityRoot  string
	ManifestSHA256 [sha256.Size]byte
	ToolScopes     map[string][]string
}

var errPackagedRuntime = errors.New("Google Workspace packaged runtime rejected")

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
type packagedInventory struct {
	Schema   int                       `json:"schema"`
	Python   string                    `json:"python"`
	Upstream string                    `json:"upstream"`
	Platform string                    `json:"platform"`
	Members  map[string]packagedMember `json:"members"`
}

// BuildPackagedPrivateToolRuntime performs point-in-time, non-executing checks
// only. It neither launches nor accesses credentials. The trusted installer must
// protect the bundle and its ancestors for the entire runtime lifetime; these
// checks are not a concurrent-filesystem sandbox or lifetime revalidation.
// Registry membership/aliases and scope slices are copied; existing Tool
// implementations remain trusted shared objects, not generically cloneable data.
func BuildPackagedPrivateToolRuntime(ctx context.Context, spec PackagedPrivateToolRuntimeSpec, registry *agenttools.Registry) (*PrivateToolRuntime, error) {
	if ctx == nil {
		return nil, errPackagedRuntime
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if runtime.GOOS != "darwin" || runtime.GOARCH != "arm64" || registry == nil || spec.ManifestSHA256 == ([32]byte{}) {
		return nil, errPackagedRuntime
	}
	if !packagedRoot(spec.BundleRoot, false) || !packagedRoot(spec.AuthorityRoot, true) || packagedOverlap(spec.BundleRoot, spec.AuthorityRoot) {
		return nil, errPackagedRuntime
	}
	scopes := make(map[string][]string, len(spec.ToolScopes))
	if len(spec.ToolScopes) == 0 {
		return nil, errPackagedRuntime
	}
	for id, values := range spec.ToolScopes {
		if !packagedText(id) || len(values) == 0 {
			return nil, errPackagedRuntime
		}
		seen := map[string]bool{}
		for _, s := range values {
			if !packagedText(s) || seen[s] {
				return nil, errPackagedRuntime
			}
			seen[s] = true
		}
		scopes[id] = append([]string(nil), values...)
	}
	path := filepath.Join(spec.BundleRoot, packagedManifest)
	st, err := os.Lstat(path)
	if err != nil || !packagedFile(st) || st.Mode().Perm() != 0644 || !packagedPathACL(path, st) {
		return nil, errPackagedRuntime
	}
	raw, err := os.ReadFile(path)
	// The raw-byte anchor is checked BEFORE any JSON interpretation or inventory.
	if err != nil || sha256.Sum256(raw) != spec.ManifestSHA256 {
		return nil, errPackagedRuntime
	}
	var manifest packagedInventory
	if !packagedJSON(raw) || json.Unmarshal(raw, &manifest) != nil || manifest.Schema != 1 || manifest.Python != "3.13.9" || manifest.Upstream != "6df4ad5a9fd1209f1e946c12cdffa64226b5f694" || manifest.Platform != "darwin-arm64" || len(manifest.Members) == 0 {
		return nil, errPackagedRuntime
	}
	// Decode member records strictly (unlike extensible retained provenance metadata).
	var top map[string]json.RawMessage
	if json.Unmarshal(raw, &top) != nil || !packagedMetadata(top, manifest.Members) {
		return nil, errPackagedRuntime
	}
	var records map[string]map[string]json.RawMessage
	if json.Unmarshal(top["members"], &records) != nil {
		return nil, errPackagedRuntime
	}
	for _, record := range records {
		if len(record) != 2 || record["sha256"] == nil || record["mode"] == nil {
			return nil, errPackagedRuntime
		}
	}
	d := json.NewDecoder(bytes.NewReader(top["members"]))
	d.DisallowUnknownFields()
	if d.Decode(&manifest.Members) != nil {
		return nil, errPackagedRuntime
	}
	for name, member := range manifest.Members {
		if !packagedName(name, false) || !packagedNamespace(name, false) || name == packagedManifest || !packagedDigest(member.SHA256) || (member.Mode != 0644 && member.Mode != 0755) {
			return nil, errPackagedRuntime
		}
	}
	seen := map[string]bool{}
	spellings := map[string]string{}
	err = filepath.WalkDir(spec.BundleRoot, func(path string, entry os.DirEntry, walkErr error) error {
		if e := ctx.Err(); e != nil {
			return e
		}
		if walkErr != nil {
			return errPackagedRuntime
		}
		if path == spec.BundleRoot {
			return nil
		}
		name, e := filepath.Rel(spec.BundleRoot, path)
		if e != nil || !packagedName(name, entry.IsDir()) || !packagedNamespace(name, entry.IsDir()) {
			return errPackagedRuntime
		}
		folded := strings.ToLower(name)
		if old, ok := spellings[folded]; ok && old != name {
			return errPackagedRuntime
		}
		spellings[folded] = name
		info, e := entry.Info()
		if e != nil || !packagedOwned(info, false) || !packagedPathACL(path, info) {
			return errPackagedRuntime
		}
		if info.IsDir() {
			return nil
		}
		if !packagedFile(info) {
			return errPackagedRuntime
		}
		if name == packagedManifest {
			return nil
		}
		want, ok := manifest.Members[name]
		if !ok || uint32(info.Mode().Perm()) != want.Mode {
			return errPackagedRuntime
		}
		f, e := os.Open(path)
		if e != nil {
			return errPackagedRuntime
		}
		h := sha256.New()
		_, e = io.Copy(h, f)
		closeErr := f.Close()
		if e != nil || closeErr != nil || hex.EncodeToString(h.Sum(nil)) != want.SHA256 {
			return errPackagedRuntime
		}
		seen[name] = true
		return nil
	})
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errPackagedRuntime
	}
	if len(seen) != len(manifest.Members) {
		return nil, errPackagedRuntime
	}
	required := map[string]uint32{"launch": 0755, "entry.py": 0644, "bundle_verify.py": 0644, "runtime/bin/python3.13": 0755, "runtime/lib/python3.13/os.py": 0644, "source/cercano_bundle_policy.py": 0644, "source/core/tool_tiers.yaml": 0644}
	for _, n := range []string{"__init__", "workspace_app", "private_launcher", "private_admission", "upstream_strict"} {
		required["source/cercano_google_strict/"+n+".py"] = 0644
	}
	for n, mode := range required {
		if m, ok := manifest.Members[n]; !ok || m.Mode != mode {
			return nil, errPackagedRuntime
		}
	}
	for n, text := range map[string]string{"launch": packagedLauncher, "entry.py": packagedEntry} {
		b, e := os.ReadFile(filepath.Join(spec.BundleRoot, n))
		if e != nil || string(b) != text {
			return nil, errPackagedRuntime
		}
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	names := make([]string, 0)
	for _, tool := range registry.All() {
		names = append(names, tool.Name())
	}
	return &PrivateToolRuntime{Root: spec.AuthorityRoot, Executable: filepath.Join(spec.BundleRoot, "launch"), ToolScopes: scopes, Registry: registry.Subset(names)}, nil
}

func packagedText(s string) bool {
	if s == "" || !utf8.ValidString(s) {
		return false
	}
	for _, c := range s {
		if c <= 32 || c == 127 {
			return false
		}
	}
	return true
}
func packagedOverlap(a, b string) bool {
	// Compare directory identities as well as spellings: Darwin volumes commonly
	// alias case variants, so a lexical prefix check alone cannot separate roots.
	for _, pair := range [][2]string{{a, b}, {b, a}} {
		root, err := os.Lstat(pair[0])
		if err != nil {
			return true
		}
		for p := pair[1]; ; p = filepath.Dir(p) {
			st, err := os.Lstat(p)
			if err != nil || os.SameFile(root, st) {
				return true
			}
			if p == "/" {
				break
			}
		}
	}
	return false
}
func packagedDigest(s string) bool {
	b, e := hex.DecodeString(s)
	return e == nil && len(b) == 32 && s == strings.ToLower(s)
}
func packagedName(name string, dir bool) bool {
	if name == "" || !utf8.ValidString(name) || strings.ContainsAny(name, "\\:") {
		return false
	}
	for _, c := range name {
		if c < 32 {
			return false
		}
	}
	for _, p := range strings.Split(name, "/") {
		if p == "" || p == "." || p == ".." {
			return false
		}
		// ASCII-only names fail closed on Unicode case-fold/filesystem aliases.
		for _, c := range p {
			if c > 126 {
				return false
			}
		}
		p = strings.ToLower(p)
		stem := strings.Split(p, ".")[0]
		if p == ".git" || p == "__pycache__" || p == "pyvenv.cfg" || strings.HasSuffix(p, ".pyc") || strings.HasSuffix(p, ".pyo") || strings.HasSuffix(p, ".pth") || stem == "sitecustomize" || stem == "usercustomize" {
			return false
		}
		if stem == "cercano_bundle_policy" && (name != "source/cercano_bundle_policy.py" || dir) {
			return false
		}
	}
	return true
}

// Token traversal rejects duplicate keys at EVERY depth, trailing documents and
// invalid UTF-8. Extensible provenance remains covered by the raw-byte anchor.
func packagedJSON(raw []byte) bool {
	if !utf8.Valid(raw) {
		return false
	}
	d := json.NewDecoder(bytes.NewReader(raw))
	d.UseNumber()
	var value func() bool
	value = func() bool {
		t, e := d.Token()
		if e != nil {
			return false
		}
		delim, ok := t.(json.Delim)
		if !ok {
			return true
		}
		switch delim {
		case '{':
			keys := map[string]bool{}
			for d.More() {
				k, e := d.Token()
				if e != nil {
					return false
				}
				s, ok := k.(string)
				if !ok || keys[s] {
					return false
				}
				keys[s] = true
				if !value() {
					return false
				}
			}
			t, e = d.Token()
			return e == nil && t == json.Delim('}')
		case '[':
			for d.More() {
				if !value() {
					return false
				}
			}
			t, e = d.Token()
			return e == nil && t == json.Delim(']')
		}
		return false
	}
	if !value() {
		return false
	}
	_, e := d.Token()
	return e == io.EOF
}

// Only assembler-generated root files and the three artifact trees are admitted.
// Empty directories are allowed within artifact trees, never at bootstrap roots.
func packagedNamespace(name string, dir bool) bool {
	parts := strings.Split(name, "/")
	switch parts[0] {
	case "runtime", "dependencies", "source":
		return len(parts) > 1 || dir
	case packagedManifest, "launch", "entry.py", "bundle_verify.py":
		return len(parts) == 1 && !dir
	}
	return false
}

// Schema field names are exact and case-sensitive. Provenance alone is
// extensible; its nonemptiness matches the assembler's Python truth test, not
// signature verification or evidence of origin.
func packagedKeys(raw json.RawMessage, keys ...string) bool {
	var obj map[string]json.RawMessage
	if json.Unmarshal(raw, &obj) != nil || len(obj) != len(keys) {
		return false
	}
	for _, k := range keys {
		if obj[k] == nil {
			return false
		}
	}
	return true
}
func packagedProvenance(raw json.RawMessage) bool {
	d := json.NewDecoder(bytes.NewReader(raw))
	d.UseNumber()
	var v any
	if d.Decode(&v) != nil {
		return false
	}
	switch v := v.(type) {
	case nil:
		return false
	case bool:
		return v
	case string:
		return v != ""
	case []any:
		return len(v) != 0
	case map[string]any:
		return len(v) != 0
	case json.Number:
		// Python JSON integers are arbitrary precision; fractional/exponent
		// numbers use IEEE float semantics (including underflow to zero).
		if strings.ContainsAny(string(v), ".eE") {
			n, _ := strconv.ParseFloat(string(v), 64)
			return n != 0
		}
		return strings.TrimLeft(string(v), "-0") != ""
	}
	return false
}

// bundle.py requires name/version/licenses and preserves real_bundle.py's
// optional wheel/license metadata. Do not use Go's case-insensitive struct
// matching here. Nullable license metadata is exactly email metadata's str/None;
// license_gap is a JSON bool and wheel_sha256 is a lowercase SHA-256 digest.
func packagedDistribution(raw json.RawMessage) bool {
	var obj map[string]json.RawMessage
	if json.Unmarshal(raw, &obj) != nil {
		return false
	}
	for _, key := range []string{"name", "version", "licenses"} {
		if obj[key] == nil {
			return false
		}
	}
	for key, value := range obj {
		switch key {
		case "name", "version", "licenses": // Validated below with member coverage.
		case "license_expression", "license_header":
			var text *string
			if json.Unmarshal(value, &text) != nil {
				return false
			}
		case "license_gap":
			if string(value) != "true" && string(value) != "false" {
				return false
			}
		case "wheel_sha256":
			var digest string
			if json.Unmarshal(value, &digest) != nil || !packagedDigest(digest) {
				return false
			}
		default:
			return false
		}
	}
	return true
}
func packagedMetadata(top map[string]json.RawMessage, members map[string]packagedMember) bool {
	if len(top) != 7 {
		return false
	}
	for _, k := range []string{"schema", "python", "upstream", "platform", "members", "artifacts", "distributions"} {
		if top[k] == nil {
			return false
		}
	}
	var records map[string]json.RawMessage
	if json.Unmarshal(top["artifacts"], &records) != nil {
		return false
	}
	for _, raw := range records {
		if !packagedKeys(raw, "sha256", "files", "version", "provenance", "licenses") {
			return false
		}
	}
	var distRecords []json.RawMessage
	if json.Unmarshal(top["distributions"], &distRecords) != nil {
		return false
	}
	for _, raw := range distRecords {
		if !packagedDistribution(raw) {
			return false
		}
	}

	var artifacts map[string]struct {
		SHA256     string            `json:"sha256"`
		Files      map[string]string `json:"files"`
		Version    string            `json:"version"`
		Provenance json.RawMessage   `json:"provenance"`
		Licenses   []string          `json:"licenses"`
	}
	if json.Unmarshal(top["artifacts"], &artifacts) != nil || len(artifacts) != 3 {
		return false
	}
	for _, role := range []string{"runtime", "dependencies", "source"} {
		a, ok := artifacts[role]
		if !ok || !packagedDigest(a.SHA256) || a.Version == "" || !packagedProvenance(a.Provenance) || len(a.Files) == 0 || len(a.Licenses) == 0 {
			return false
		}
		for n, h := range a.Files {
			if !packagedName(role+"/"+n, false) || !packagedDigest(h) || members[role+"/"+n].SHA256 != h {
				return false
			}
		}
		for n := range members {
			if strings.HasPrefix(n, role+"/") {
				if _, ok := a.Files[strings.TrimPrefix(n, role+"/")]; !ok {
					return false
				}
			}
		}
		for _, n := range a.Licenses {
			if _, ok := a.Files[n]; !ok || !packagedName(n, false) {
				return false
			}
		}
	}
	var distributions []struct {
		Name     string   `json:"name"`
		Version  string   `json:"version"`
		Licenses []string `json:"licenses"`
	}
	if json.Unmarshal(top["distributions"], &distributions) != nil || len(distributions) == 0 {
		return false
	}
	for _, d := range distributions {
		if d.Name == "" || d.Version == "" || len(d.Licenses) == 0 {
			return false
		}
		for _, n := range d.Licenses {
			if !packagedName(n, false) || members["dependencies/"+n].SHA256 == "" {
				return false
			}
		}
	}
	return true
}
