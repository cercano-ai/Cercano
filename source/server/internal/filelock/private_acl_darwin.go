package filelock

import (
	"golang.org/x/sys/unix"
	"os"
	"unsafe"
)

// Request the descriptor's extended security attribute. Any ACL is rejected:
// mode bits alone cannot establish rename safety in the presence of allow ACEs.
// Unknown/unsupported permission inspection fails closed, not mode-only.
func noAuthorityACL(f *os.File) bool {
	attrs := unix.Attrlist{Bitmapcount: 5, Commonattr: unix.ATTR_CMN_EXTENDED_SECURITY}
	// The packed reply begins with total length then an attrreference (offset,
	// length). An absent ACL has a zero length. ERANGE for larger ACLs rejects.
	var reply [16]uint32
	_, _, errno := unix.Syscall6(unix.SYS_FGETATTRLIST, f.Fd(), uintptr(unsafe.Pointer(&attrs)), uintptr(unsafe.Pointer(&reply[0])), uintptr(len(reply)*4), 0, 0)
	return errno == 0 && reply[0] >= 12 && reply[2] == 0
}
