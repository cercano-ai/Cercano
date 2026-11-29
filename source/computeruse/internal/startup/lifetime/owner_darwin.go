//go:build darwin

// Package lifetime provides an isolated inherited Darwin flock primitive, not
// discovery, a protected-path adapter, session authority or authentication.
package lifetime

import (
	"errors"
	"os"
	"os/exec"
	"sync"

	"golang.org/x/sys/unix"
)

var (
	ErrContended = errors.New("lifetime: contended")
	ErrUncertain = errors.New("lifetime: uncertain")
)

// Owner is an opaque descriptor owner. Copies of this interface alias the same
// synchronized state; no descriptor or borrowed *os.File is exposed.
// Close drops only this reference, never explicitly unlocks the shared flock.
// Start appends the lock to cmd.ExtraFiles (child fd 3+original length), holds
// ownership through cmd.Start, then restores ExtraFiles. Caller exclusively owns
// cmd during this call and must not use CommandContext for a broker lifetime.
// Start neither closes the parent owner nor waits/reaps the child. Even a failed
// Start is not an absence assertion. The caller must Close when it can no longer
// launch/publish/serve; a successful child must adopt before further execs.
// Errors are static; all Start errors are uncertain.
type Owner interface {
	Close() error
	Start(cmd *exec.Cmd) error
}

type owner struct {
	mu   sync.Mutex
	file *os.File
}

// Acquire takes a nonblocking exclusive flock on an already-open regular file.
// TRUSTED CALLER: validate the stable inode, protected directory/path, ownership,
// permissions, filesystem locking semantics and runtime scope; prevent unlink,
// replacement and hostile opens for the entire reservation lifetime. This API
// performs no path opening or authority checks. The file must be exclusively
// owned by the caller, without aliases/duplicates or concurrent users.
// On success ownership transfers: caller must never use/close f again. On ANY
// failure caller retains f and must close it; CLOEXEC may have been set. Only
// ErrContended means lock contention, never authenticated presence or readiness.
func Acquire(f *os.File) (Owner, error) {
	if err := prepare(f); err != nil {
		return nil, err
	}
	err := unix.Flock(int(f.Fd()), unix.LOCK_EX|unix.LOCK_NB)
	if err == unix.EWOULDBLOCK {
		return nil, ErrContended
	}
	if err != nil {
		return nil, ErrUncertain
	}
	return &owner{file: f}, nil
}

// Adopt is a TRUSTED BOOTSTRAP boundary, not verification of inherited ownership.
// The caller must supply the exclusively owned wrapper for the exact descriptor
// inherited from Acquire/Start with the lock continuously held. It must not be a
// borrowed descriptor, independently opened file, or duplicate os.File wrapper.
// Adoption never reopens or flocks: acquisition could silently create a missing
// lock, not prove inheritance. Adopt must finish before concurrent spawning.
// It sets CLOEXEC to prevent ordinary descendant exec retention (explicit
// ExtraFiles can still transfer it). Success/failure ownership is as in Acquire.
func Adopt(f *os.File) (Owner, error) {
	if err := prepare(f); err != nil {
		return nil, err
	}
	return &owner{file: f}, nil
}

func prepare(f *os.File) error {
	if f == nil {
		return ErrUncertain
	}
	info, err := f.Stat()
	if err != nil || !info.Mode().IsRegular() {
		return ErrUncertain
	}
	flags, err := unix.FcntlInt(f.Fd(), unix.F_GETFD, 0)
	if err != nil {
		return ErrUncertain
	}
	if _, err = unix.FcntlInt(f.Fd(), unix.F_SETFD, flags|unix.FD_CLOEXEC); err != nil {
		return ErrUncertain
	}
	return nil
}

func (o *owner) Close() error {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.file == nil {
		return nil
	}
	err := o.file.Close()
	o.file = nil // Never retry close on a potentially reused descriptor.
	if err != nil {
		return ErrUncertain
	}
	return nil
}

func (o *owner) Start(cmd *exec.Cmd) error {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.file == nil || cmd == nil {
		return ErrUncertain
	}
	previous := cmd.ExtraFiles
	// Separate backing storage avoids leaking a borrowed descriptor via capacity.
	files := make([]*os.File, len(previous)+1)
	copy(files, previous)
	files[len(previous)] = o.file
	cmd.ExtraFiles = files
	defer func() { cmd.ExtraFiles = previous }()
	if err := cmd.Start(); err != nil {
		return ErrUncertain
	}
	return nil
}
