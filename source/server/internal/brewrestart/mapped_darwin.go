//go:build darwin && cgo

package brewrestart

/*
#include <errno.h>
#include <libproc.h>
#include <stdint.h>
#include <string.h>
#include <sys/proc_info.h>

// One step of a walk over a process's memory map. It reports the region at or
// after *addr and moves *addr past it. A region with no file reports inode 0.
static int cercano_mapped_region(int pid, uint64_t *addr, char *path, uint64_t *dev, uint64_t *ino) {
 struct proc_regionwithpathinfo r;
 memset(&r, 0, sizeof(r));
 errno = 0;
 if (proc_pidinfo(pid, PROC_PIDREGIONPATHINFO, *addr, &r, sizeof(r)) != sizeof(r))
  return errno ? errno : EAGAIN;
 uint64_t next = r.prp_prinfo.pri_address + r.prp_prinfo.pri_size;
 if (next <= *addr) return EOVERFLOW;
 *addr = next;
 *dev = r.prp_vip.vip_vi.vi_stat.vst_dev;
 *ino = r.prp_vip.vip_vi.vi_stat.vst_ino;
 strlcpy(path, r.prp_vip.vip_path, MAXPATHLEN);
 return 0;
}
*/
import "C"

import (
	"context"
	"fmt"
	"syscall"
)

// mappedFile is one file that the kernel reports as mapped into a process.
type mappedFile struct {
	Path          string
	Device, Inode uint64
}

// A process with more regions than this is not classified.
const mappedRegionLimit = 1 << 20

// mappedFiles lists the distinct files mapped into a process. A running image
// stays mapped for the life of the process, so this identifies the executable
// when the saved launch path is relative and after the file is unlinked. It
// reads kernel state only; it never opens the process and never signals it.
func mappedFiles(ctx context.Context, pid int) ([]mappedFile, error) {
	if pid <= 0 || int64(pid) > 2147483647 {
		return nil, fmt.Errorf("invalid PID %d", pid)
	}
	type key struct{ device, inode uint64 }
	seen := map[key]bool{}
	var files []mappedFile
	var addr, dev, ino C.uint64_t
	var path [C.MAXPATHLEN]C.char
	for n := 0; n < mappedRegionLimit; n++ {
		if n&0xfff == 0 {
			if err := ctx.Err(); err != nil {
				return nil, err
			}
		}
		code := syscall.Errno(C.cercano_mapped_region(C.int(pid), &addr, &path[0], &dev, &ino))
		// The kernel reports EINVAL when no region remains above the address.
		if code == syscall.EINVAL && n > 0 {
			return files, nil
		}
		if code != 0 {
			return nil, code
		}
		if ino == 0 || seen[key{uint64(dev), uint64(ino)}] {
			continue
		}
		seen[key{uint64(dev), uint64(ino)}] = true
		files = append(files, mappedFile{Path: C.GoString(&path[0]), Device: uint64(dev), Inode: uint64(ino)})
	}
	return nil, fmt.Errorf("memory map too large")
}
