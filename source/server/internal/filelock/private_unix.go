//go:build darwin || linux

package filelock

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"syscall"

	"golang.org/x/sys/unix"
)

// PrivateAuthority is an opt-in lock namespace for Google credentials. It does
// not change TryLock's contract for existing users. Only local Unix filesystems
// with working flock and ordinary Unix ownership/rename semantics are supported.
// Root and the current uid are trusted; another process with the same uid (or
// root) is not an adversarial boundary. No native credential data is stored here.
type PrivateAuthority struct {
	path     string
	identity os.FileInfo
}

var errUnsafeAuthority = errors.New("unsafe private lock authority")

func safeDirectory(info os.FileInfo, leaf bool) bool {
	st, ok := info.Sys().(*syscall.Stat_t)
	if !ok || !info.IsDir() {
		return false
	}
	uid := uint32(os.Geteuid())
	if leaf {
		return st.Uid == uid && info.Mode().Perm()&0077 == 0
	}
	// A trusted sticky directory (e.g. /tmp) protects entries owned by root or
	// this uid from other users' rename/unlink even when writable by everyone.
	return (st.Uid == 0 || st.Uid == uid) && (info.Mode().Perm()&0022 == 0 || info.Mode()&os.ModeSticky != 0)
}

// openPrivateRoot walks from / via held directory descriptors. Check each
// parent before creating/opening its child, so untrusted rename cannot redirect
// the walk. All children (including those under sticky parents) must themselves
// be owned by root/current uid; the private leaf must be current-uid owned.
func openPrivateRoot(path string, create bool) (*os.File, error) {
	if !filepath.IsAbs(path) || filepath.Clean(path) == "/" {
		return nil, errUnsafeAuthority
	}
	fd, err := unix.Open("/", unix.O_RDONLY|unix.O_DIRECTORY|unix.O_CLOEXEC, 0)
	if err != nil {
		return nil, err
	}
	dir := os.NewFile(uintptr(fd), "/")
	parts := strings.Split(strings.TrimPrefix(filepath.Clean(path), "/"), "/")
	for _, part := range parts {
		info, err := dir.Stat()
		if err != nil || !safeDirectory(info, false) || !noAuthorityACL(dir) {
			dir.Close()
			return nil, errUnsafeAuthority
		}
		next, err := unix.Openat(int(dir.Fd()), part, unix.O_RDONLY|unix.O_DIRECTORY|unix.O_NOFOLLOW|unix.O_CLOEXEC, 0)
		if errors.Is(err, unix.ENOENT) && create {
			err = unix.Mkdirat(int(dir.Fd()), part, 0700)
			if err == nil || errors.Is(err, unix.EEXIST) {
				next, err = unix.Openat(int(dir.Fd()), part, unix.O_RDONLY|unix.O_DIRECTORY|unix.O_NOFOLLOW|unix.O_CLOEXEC, 0)
			}
		}
		dir.Close()
		if err != nil {
			return nil, err
		}
		dir = os.NewFile(uintptr(next), part)
	}
	info, err := dir.Stat()
	if err != nil || !safeDirectory(info, true) || !noAuthorityACL(dir) {
		dir.Close()
		return nil, errUnsafeAuthority
	}
	return dir, nil
}

func NewPrivateAuthority(path string) (*PrivateAuthority, error) {
	f, err := openPrivateRoot(path, true)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil {
		return nil, err
	}
	return &PrivateAuthority{filepath.Clean(path), info}, nil
}

func (a *PrivateAuthority) TryLock(name string) (func(), bool, error) {
	if name == "" || filepath.Base(name) != name || name == "." || name == ".." {
		return nil, false, errUnsafeAuthority
	}
	dir, err := openPrivateRoot(a.path, false)
	if err != nil {
		return nil, false, err
	}
	defer dir.Close()
	info, err := dir.Stat()
	if err != nil || !os.SameFile(a.identity, info) {
		return nil, false, errUnsafeAuthority
	}
	fd, err := unix.Openat(int(dir.Fd()), name, unix.O_CREAT|unix.O_RDWR|unix.O_NOFOLLOW|unix.O_CLOEXEC|unix.O_NONBLOCK, 0600)
	if err != nil {
		return nil, false, err
	}
	f := os.NewFile(uintptr(fd), name)
	info, err = f.Stat()
	if err != nil {
		f.Close()
		return nil, false, err
	}
	st, ok := info.Sys().(*syscall.Stat_t)
	if !ok || !info.Mode().IsRegular() || info.Mode().Perm()&0077 != 0 || st.Uid != uint32(os.Geteuid()) || st.Nlink != 1 || !noAuthorityACL(f) {
		f.Close()
		return nil, false, errUnsafeAuthority
	}
	locked, err := lockFile(f)
	if err != nil || !locked {
		f.Close()
		return nil, false, err
	}
	var once sync.Once
	return func() { once.Do(func() { unlockFile(f); f.Close() }) }, true, nil
}

// Validate rechecks the launch-time authority without acquiring another lock or
// creating missing paths. It may be used while an existing lease is held.
// Like TryLock, this assumes root/current UID do not race namespace mutations;
// it is not a descriptor-relative guarantee for subsequent pathname operations.
func (a *PrivateAuthority) Validate() error {
	dir, err := openPrivateRoot(a.path, false)
	if err != nil {
		return err
	}
	defer dir.Close()
	info, err := dir.Stat()
	if err != nil || !os.SameFile(a.identity, info) {
		return errUnsafeAuthority
	}
	named, err := os.Lstat(a.path)
	if err != nil || !os.SameFile(info, named) {
		return errUnsafeAuthority
	}
	return nil
}
