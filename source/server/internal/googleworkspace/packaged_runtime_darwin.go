//go:build darwin

package googleworkspace

import (
	"golang.org/x/sys/unix"
	"os"
	"path/filepath"
	"syscall"
	"unsafe"
)

func packagedOwned(st os.FileInfo, ancestor bool) bool {
	s, ok := st.Sys().(*syscall.Stat_t)
	if !ok || (s.Uid != uint32(os.Getuid()) && (!ancestor || s.Uid != 0)) || st.Mode()&(os.ModeSymlink|os.ModeSetuid|os.ModeSetgid) != 0 {
		return false
	}
	if st.Mode()&os.ModeSticky != 0 {
		return ancestor && s.Uid == 0 && st.IsDir()
	}
	return st.Mode().Perm()&0022 == 0
}
func packagedFile(st os.FileInfo) bool {
	s, ok := st.Sys().(*syscall.Stat_t)
	return ok && st.Mode().IsRegular() && s.Nlink == 1 && packagedOwned(st, false)
}
func packagedRoot(path string, private bool) bool {
	if !filepath.IsAbs(path) || filepath.Clean(path) != path || path == "/" {
		return false
	}
	for p := path; ; p = filepath.Dir(p) {
		st, e := os.Lstat(p)
		if e != nil || !st.IsDir() || !packagedOwned(st, p != path) || !packagedPathACL(p, st) {
			return false
		}
		if p == path && private && st.Mode().Perm() != 0700 {
			return false
		}
		if p == "/" {
			break
		}
	}
	return true
}

// Nonmutating descriptor ACL inspection, using the same fail-closed Darwin
// extended-security query as filelock's unexported noAuthorityACL. No existing
// exported noncreating verifier accepts arbitrary bundle files/directories.
// Reject all ACLs (including deny-only ACLs), unknown replies and unsupported
// filesystems. This does not bind later pathname reads or the runtime lifetime.
func packagedPathACL(path string, want os.FileInfo) bool {
	if !want.IsDir() && !want.Mode().IsRegular() {
		return false
	}
	fd, err := unix.Open(path, unix.O_RDONLY|unix.O_NOFOLLOW|unix.O_CLOEXEC|unix.O_NONBLOCK, 0)
	if err != nil {
		return false
	}
	f := os.NewFile(uintptr(fd), path)
	defer f.Close()
	got, err := f.Stat()
	if err != nil || !os.SameFile(want, got) {
		return false
	}
	attrs := unix.Attrlist{Bitmapcount: 5, Commonattr: unix.ATTR_CMN_EXTENDED_SECURITY}
	var reply [16]uint32
	_, _, errno := unix.Syscall6(unix.SYS_FGETATTRLIST, f.Fd(), uintptr(unsafe.Pointer(&attrs)), uintptr(unsafe.Pointer(&reply[0])), uintptr(len(reply)*4), 0, 0)
	return errno == 0 && packagedACLReply(reply)
}
func packagedACLReply(reply [16]uint32) bool {
	return reply[0] >= 12 && reply[0] <= 64 && reply[2] == 0
}
