package filelock

import (
	"errors"
	"golang.org/x/sys/unix"
	"os"
)

// Reject access ACLs rather than inferring safety from mode bits. Default ACLs
// do not grant access to the directory itself; created children are checked too.
func noAuthorityACL(f *os.File) bool {
	_, err := unix.Fgetxattr(int(f.Fd()), "system.posix_acl_access", nil)
	return errors.Is(err, unix.ENODATA) || errors.Is(err, unix.ENOTSUP)
}
