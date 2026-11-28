package filelock

import (
	"os"
	"os/exec"
	"path/filepath"
	"testing"
)

func TestPrivateAuthorityRejectsACLAncestors(t *testing.T) {
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if err = os.Chmod(root, 0700); err != nil {
		t.Fatal(err)
	}
	if out, err := exec.Command("/bin/chmod", "+a", "everyone allow delete_child", root).CombinedOutput(); err != nil {
		t.Fatalf("create temporary ACL: %v: %s", err, out)
	}
	defer exec.Command("/bin/chmod", "-N", root).Run()
	if _, err = NewPrivateAuthority(filepath.Join(root, "locks")); err == nil {
		t.Fatal("accepted ACL-bearing ancestor")
	}
}
