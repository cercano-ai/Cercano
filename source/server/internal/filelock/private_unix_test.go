//go:build darwin || linux

package filelock

import (
	"os"
	"path/filepath"
	"syscall"
	"testing"
)

type authorityInfo struct {
	os.FileInfo
	mode os.FileMode
	uid  uint32
}

func (i authorityInfo) Mode() os.FileMode { return i.mode }
func (i authorityInfo) IsDir() bool       { return i.mode.IsDir() }
func (i authorityInfo) Sys() any          { return &syscall.Stat_t{Uid: i.uid} }

func TestPrivateAuthorityOwnerAndStickyPolicy(t *testing.T) {
	uid := uint32(os.Geteuid())
	other := uid + 1
	for _, tc := range []struct {
		name       string
		uid        uint32
		mode       os.FileMode
		leaf, want bool
	}{
		{"wrong-owner-private", other, os.ModeDir | 0700, true, false},
		{"wrong-owner-ancestor", other, os.ModeDir | 0755, false, false},
		{"wrong-owner-sticky", other, os.ModeDir | os.ModeSticky | 0777, false, false},
		{"root-sticky", 0, os.ModeDir | os.ModeSticky | 0777, false, true},
		{"owned-sticky", uid, os.ModeDir | os.ModeSticky | 0777, false, true},
		{"writable-no-sticky", uid, os.ModeDir | 0777, false, false},
		{"sticky-not-private-leaf", uid, os.ModeDir | os.ModeSticky | 0777, true, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			if got := safeDirectory(authorityInfo{mode: tc.mode, uid: tc.uid}, tc.leaf); got != tc.want {
				t.Fatalf("safe = %v", got)
			}
		})
	}
}

func TestPrivateAuthorityRejectsLockAliases(t *testing.T) {
	for _, kind := range []string{"symlink", "hardlink", "public"} {
		t.Run(kind, func(t *testing.T) {
			root, err := filepath.EvalSymlinks(t.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			if err := os.Chmod(root, 0700); err != nil {
				t.Fatal(err)
			}
			a, err := NewPrivateAuthority(root)
			if err != nil {
				t.Fatal(err)
			}
			target := filepath.Join(root, "target")
			if err = os.WriteFile(target, nil, 0600); err != nil {
				t.Fatal(err)
			}
			lock := filepath.Join(root, "commit.lock")
			switch kind {
			case "symlink":
				err = os.Symlink(target, lock)
			case "hardlink":
				err = os.Link(target, lock)
			case "public":
				err = os.WriteFile(lock, nil, 0600)
				if err == nil {
					err = os.Chmod(lock, 0666)
				}
			}
			if err != nil {
				t.Fatal(err)
			}
			release, ok, err := a.TryLock("commit.lock")
			if release != nil {
				release()
			}
			if err == nil || ok {
				t.Fatal("unsafe lock accepted", ok, err)
			}
		})
	}
}

func TestPrivateAuthorityValidateExistingLease(t *testing.T) {
	base, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root := filepath.Join(base, "authority")
	a, err := NewPrivateAuthority(root)
	if err != nil {
		t.Fatal(err)
	}
	unlock, ok, err := a.TryLock("transport.lock")
	if err != nil || !ok {
		t.Fatal(err)
	}
	defer unlock()
	if err = a.Validate(); err != nil {
		t.Fatal("validation reacquired existing lease", err)
	}
	if err = os.Chmod(root, 0755); err != nil {
		t.Fatal(err)
	}
	if a.Validate() == nil {
		t.Fatal("unsafe authority accepted")
	}
	os.Chmod(root, 0700)
	if err = os.Rename(root, root+".old"); err != nil {
		t.Fatal(err)
	}
	if a.Validate() == nil {
		t.Fatal("missing authority accepted")
	}
	if _, err = os.Lstat(root); !os.IsNotExist(err) {
		t.Fatal("validation created missing path")
	}
	if err = os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	if a.Validate() == nil {
		t.Fatal("replacement split existing lease")
	}
}
