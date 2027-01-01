//go:build !windows

package desktop

import (
	"errors"
	"os"
	"os/exec"
	"syscall"
)

func lockFile(f *os.File) error { return syscall.Flock(int(f.Fd()), syscall.LOCK_EX) }
func unlockFile(f *os.File)     { syscall.Flock(int(f.Fd()), syscall.LOCK_UN) }

// processAlive reports whether pid exists. EPERM means it exists but belongs
// to someone else, which still counts as alive.
func processAlive(pid int) bool {
	if pid <= 0 {
		return false
	}
	err := syscall.Kill(pid, 0)
	return err == nil || errors.Is(err, syscall.EPERM)
}

// stopProcess asks pid to exit (SIGTERM), or kills it when force is set.
func stopProcess(pid int, force bool) {
	if force {
		syscall.Kill(pid, syscall.SIGKILL)
	} else {
		syscall.Kill(pid, syscall.SIGTERM)
	}
}

// detach starts cmd in its own session so it outlives this process.
func detach(cmd *exec.Cmd) { cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true} }

// newProcessGroup starts cmd in its own group, so killProcessGroup reaches
// everything it spawns.
func newProcessGroup(cmd *exec.Cmd) { cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true} }

func killProcessGroup(pid int) { syscall.Kill(-pid, syscall.SIGKILL) }
