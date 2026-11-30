package googleworkspace

import (
	"bytes"
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agenttools"
)

func TestPackagedACLReplyFailsClosed(t *testing.T) {
	for _, reply := range [][16]uint32{{}, {8}, {65}, {12, 0, 1}, {64, 0, 1000}} {
		if packagedACLReply(reply) {
			t.Fatal("accepted malformed/ACL-bearing security reply")
		}
	}
	if !packagedACLReply([16]uint32{12, 0, 0}) {
		t.Fatal("rejected absent ACL")
	}
}

func TestPackagedACLInspection(t *testing.T) {
	f := newPackagedFixture(t)
	a, err := os.Lstat(f.spec.BundleRoot)
	if err != nil {
		t.Fatal(err)
	}
	b, err := os.Lstat(f.spec.AuthorityRoot)
	if err != nil {
		t.Fatal(err)
	}
	if packagedPathACL(f.spec.BundleRoot, b) || packagedPathACL(f.spec.BundleRoot+"-missing", a) {
		t.Fatal("ACL inspection accepted missing/mismatched identity")
	}
}

func TestPackagedRejectsACLWithoutMutation(t *testing.T) {
	for _, which := range []string{"ancestor", "bundle", "authority", "manifest", "file", "directory"} {
		t.Run(which, func(t *testing.T) {
			f := newPackagedFixture(t)
			path := map[string]string{
				"ancestor": filepath.Dir(f.spec.BundleRoot), "bundle": f.spec.BundleRoot,
				"authority": f.spec.AuthorityRoot, "manifest": filepath.Join(f.spec.BundleRoot, packagedManifest),
				"file": filepath.Join(f.spec.BundleRoot, "bundle_verify.py"), "directory": filepath.Join(f.spec.BundleRoot, "source"),
			}[which]
			// Only a deny ACE on disposable fixtures: no grant, no permission weakening,
			// no change to live/shared authority. Removal of the fixture needs no ACL repair.
			if out, err := exec.Command("/bin/chmod", "+a", "everyone deny writeextattr", path).CombinedOutput(); err != nil {
				t.Fatalf("fixture deny ACL: %v: %s", err, out)
			}
			before, err := exec.Command("/bin/ls", "-lde", path).Output()
			if err != nil {
				t.Fatal(err)
			}
			st, err := os.Lstat(path)
			if err != nil {
				t.Fatal(err)
			}
			if packagedPathACL(path, st) {
				t.Fatal("accepted deny-only ACL")
			}
			if r, err := BuildPackagedPrivateToolRuntime(context.Background(), f.spec, agenttools.NewRegistry()); err == nil || r != nil {
				t.Fatal("accepted ACL-bearing path")
			}
			after, err := exec.Command("/bin/ls", "-lde", path).Output()
			if err != nil {
				t.Fatal(err)
			}
			if !bytes.Equal(before, after) {
				t.Fatal("builder mutated fixture ACL or permissions")
			}
		})
	}
}
