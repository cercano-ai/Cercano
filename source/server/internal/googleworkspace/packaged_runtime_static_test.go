package googleworkspace

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
)

// Opt-in static check only. Never launches/imports any bundle payload. The supplied
// anchor is an operator input, not an authenticity or installer attestation.
// Verify retained bytes then copy to a NEW canonical Go temp fixture; never
// relax protection checks or repair the retained source/ancestor permissions.
func TestPackagedRetainedBundleStatic(t *testing.T) {
	base := os.Getenv("CERCANO_PACKAGED_STATIC_BASE")
	if base == "" {
		t.Skip("no retained bundle selected; synthetic tests are not real-bundle evidence")
	}
	anchor, err := os.ReadFile(filepath.Join(base, "anchor.txt"))
	if err != nil {
		t.Fatal(err)
	}
	decoded, err := hex.DecodeString(strings.TrimSpace(string(anchor)))
	if err != nil || len(decoded) != 32 {
		t.Fatal("invalid retained anchor")
	}
	var digest [32]byte
	copy(digest[:], decoded)
	source := filepath.Join(base, "bundle")
	raw, err := os.ReadFile(filepath.Join(source, packagedManifest))
	if err != nil {
		t.Fatal(err)
	}
	if sha256.Sum256(raw) != digest {
		t.Fatal("source anchor mismatch")
	}
	var inventory packagedInventory
	if err := json.Unmarshal(raw, &inventory); err != nil {
		t.Fatal(err)
	}

	canonical, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root := filepath.Join(canonical, "bundle")
	authority := filepath.Join(canonical, "authority")
	if err := os.Mkdir(root, 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.Mkdir(authority, 0700); err != nil {
		t.Fatal(err)
	}
	var lines []string
	count := 0
	err = filepath.WalkDir(source, func(path string, entry os.DirEntry, walkErr error) error {
		if walkErr != nil {
			return walkErr
		}
		if path == source {
			return nil
		}
		rel, e := filepath.Rel(source, path)
		if e != nil {
			return e
		}
		info, e := entry.Info()
		if e != nil {
			return e
		}
		if !packagedName(rel, info.IsDir()) || !packagedNamespace(rel, info.IsDir()) {
			return fmt.Errorf("unsafe source name %s", rel)
		}
		dest := filepath.Join(root, rel)
		if info.IsDir() {
			return os.Mkdir(dest, info.Mode().Perm())
		}
		if !info.Mode().IsRegular() {
			return fmt.Errorf("nonregular source %s", rel)
		}
		data, e := os.ReadFile(path)
		if e != nil {
			return e
		}
		sum := sha256.Sum256(data)
		if rel == packagedManifest {
			if sum != digest {
				return fmt.Errorf("manifest changed")
			}
		} else {
			member, ok := inventory.Members[rel]
			if !ok || member.SHA256 != hex.EncodeToString(sum[:]) || member.Mode != uint32(info.Mode().Perm()) {
				return fmt.Errorf("source inventory mismatch: %s", rel)
			}
			count++
		}
		lines = append(lines, fmt.Sprintf("%x %04o %s", sum, info.Mode().Perm(), rel))
		return os.WriteFile(dest, data, info.Mode().Perm())
	})
	if err != nil {
		t.Fatal(err)
	}
	if count != len(inventory.Members) {
		t.Fatal("source missing members")
	}
	sort.Strings(lines)
	t.Logf("sorted inventory SHA-256=%x", sha256.Sum256([]byte(strings.Join(lines, "\n")+"\n")))
	t.Logf("NEW canonical fixture=%s; verified/copied %d members; original=%s", canonical, count, source)

	// This retained export's policy is explicitly a fixture-only five-tuple, not
	// the default/product policy. Pin its bytes without executing it.
	policy, err := os.ReadFile(filepath.Join(root, "source/cercano_bundle_policy.py"))
	if err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(policy)
	if hex.EncodeToString(sum[:]) != "d8f61d2ce3e5f45d4cb29126011d70cf60cce8b38cf99a4cf636664a93744a2e" {
		t.Fatal("retained fixture policy differs")
	}
	spec := PackagedPrivateToolRuntimeSpec{BundleRoot: root, AuthorityRoot: authority, ManifestSHA256: digest, ToolScopes: map[string][]string{"fixture.static.only": {"not-an-authorized-product-scope"}}}
	got, err := BuildPackagedPrivateToolRuntime(context.Background(), spec, agenttools.NewRegistry())
	if err != nil {
		t.Fatalf("static admission rejected (bundle protected path=%v, authority protected path=%v): %v", packagedRoot(spec.BundleRoot, false), packagedRoot(spec.AuthorityRoot, true), err)
	}
	if got.Executable != filepath.Join(root, "launch") {
		t.Fatal("wrong static executable path")
	}
	t.Logf("static build accepted manifest %x; fixture policy %x; no target execution", digest, sum)
}
