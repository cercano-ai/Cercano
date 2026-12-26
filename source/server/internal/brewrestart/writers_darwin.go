//go:build darwin && cgo

package brewrestart

import (
	"context"
	"errors"
	"fmt"
	"net/netip"
	"os"
	"path/filepath"
	"syscall"
)

// VerifyPreparedWritersAbsent qualifies only canonical prepared Cercano hosts:
// the host owns persistence and independent tasks; workers call back to that
// host and execute the same generation binary. The caller holds that generation's
// launch lock through authenticated shutdown, this observation and recovery.
// Any remaining generation process (even an ambiguous role/root) refuses recovery,
// with one exception: the shared model host. One model host serves every agent,
// it is detached at launch and outlives the host that started it, and it never
// opens the conversation store. It is excluded only when the kernel reports its
// arguments and the role is exactly "model-host"; it is never signalled.
// A process whose saved launch path is relative or unavailable cannot be named
// by path: it was started as "target/release/tool", or its file was unlinked.
// The kernel memory map then decides. It refuses when the generation binary is
// mapped and admits only a readable map that shows no generation binary. An
// unrelated same-user program must never block recovery by how it was started.
// This is deliberately NOT a file-descriptor sweep or a fence against arbitrary
// same-user tools. SQLite transactions and ownership checks protect committed
// history; interrupted external effects remain uncertain and must not be replayed.
func VerifyPreparedWritersAbsent(ctx context.Context, generation, store string) error {
	if !filepath.IsAbs(generation) || !filepath.IsAbs(store) {
		return fmt.Errorf("absolute prepared generation and store required")
	}
	return verifyPreparedWritersAbsent(ctx, generation, ListCandidates, recoveryProcessArguments, Inspect, mappedFiles)
}

// VerifyPreparedWritersAbsentExceptSelf is VerifyPreparedWritersAbsent for a
// destination host that runs recovery from the same prepared generation as the
// source. It excludes only the calling process, and only after the kernel proves
// that this process is the recorded destination: its image is the generation
// binary, its role is development-host, its one --host argument is host, and it
// holds the recorded listener. The caller must take host and endpoint from its
// exact private record. No PID is accepted from the caller. Without that proof
// the strict check applies unchanged. Workers and other hosts, including
// children of this process, still refuse.
func VerifyPreparedWritersAbsentExceptSelf(ctx context.Context, generation, store, host string, endpoint netip.AddrPort) error {
	if !filepath.IsAbs(generation) || !filepath.IsAbs(store) {
		return fmt.Errorf("absolute prepared generation and store required")
	}
	self, proofErr := preparedDestinationSelf(generation, host, endpoint)
	if proofErr != nil {
		err := VerifyPreparedWritersAbsent(ctx, generation, store)
		if errors.Is(err, ErrPreparedProcessPresent) {
			return fmt.Errorf("%w (destination self not proven: %v)", err, proofErr)
		}
		return err
	}
	return verifyPreparedWritersAbsentExcept(ctx, generation, &self, ListCandidates, recoveryProcessArguments, Inspect, mappedFiles)
}

func preparedDestinationSelf(generation, host string, endpoint netip.AddrPort) (Identity, error) {
	if host == "" {
		return Identity{}, fmt.Errorf("exact destination host required")
	}
	id, err := Inspect(os.Getpid())
	if err != nil {
		return Identity{}, err
	}
	if id.UID != uint32(os.Getuid()) || id.StartSeconds == 0 || id.Executable != filepath.Join(generation, "cercano") {
		return Identity{}, fmt.Errorf("process is not a host of this generation")
	}
	_, argv, err := recoveryProcessArguments(id.PID)
	if err != nil {
		return Identity{}, err
	}
	if upgradeArgvRole(argv) != "development-host" {
		return Identity{}, fmt.Errorf("process role is not development-host")
	}
	if err := verifyLegacyHostArg(id, host); err != nil {
		return Identity{}, err
	}
	owns, err := HoldsListener(id, endpoint)
	if err != nil {
		return Identity{}, err
	}
	if !owns {
		return Identity{}, fmt.Errorf("process does not hold the recorded listener")
	}
	return id, nil
}

// The strict default excludes no host.
func verifyPreparedWritersAbsent(ctx context.Context, generation string, list func() ([]int, error), args func(int) (string, []string, error), inspect func(int) (Identity, error), mapped func(context.Context, int) ([]mappedFile, error)) error {
	return verifyPreparedWritersAbsentExcept(ctx, generation, nil, list, args, inspect, mapped)
}

// Dependencies are passed per call so deterministic probes never replace native globals.
// A non-nil self must already be proven; its process incarnation is rechecked here.
func verifyPreparedWritersAbsentExcept(ctx context.Context, generation string, self *Identity, list func() ([]int, error), args func(int) (string, []string, error), inspect func(int) (Identity, error), mapped func(context.Context, int) ([]mappedFile, error)) error {
	pids, err := list()
	if err != nil {
		return err
	}
	image := filepath.Join(generation, "cercano")
	for _, pid := range pids {
		if err := ctx.Err(); err != nil {
			return err
		}
		executable, argv, err := args(pid)
		if err == syscall.ESRCH {
			continue
		}
		if err != nil {
			// A protected unrelated executable is not a plausible source just because
			// it shares our UID. A second kernel identity API may exclude it. Never use
			// argv[0], a basename, or a failed path lookup as negative evidence.
			id, inspectErr := inspect(pid)
			if inspectErr != nil {
				return fmt.Errorf("prepared process attribution pid=%d: argv: %v; identity: %w", pid, err, inspectErr)
			}
			executable = id.Executable
			// No readable arguments means no role evidence. Keep refusing.
			argv = nil
		}
		if executable == "" || !filepath.IsAbs(executable) {
			// Never resolve a relative path: the working directory may have changed.
			present, err := preparedImageMapped(ctx, generation, pid, mapped)
			if errors.Is(err, syscall.ESRCH) {
				continue
			}
			if err != nil {
				return fmt.Errorf("uncertain kernel executable pid=%d: %w", pid, err)
			}
			if !present {
				continue
			}
			executable = image
		}
		if executable == image {
			if upgradeArgvRole(argv) == "model-host" {
				continue
			}
			if self != nil && pid == self.PID {
				if now, err := inspect(pid); err == nil && now.SameProcess(*self) {
					continue
				}
			}
			return fmt.Errorf("%w pid=%d", ErrPreparedProcessPresent, pid)
		}
	}
	return nil
}

// preparedImageMapped reports whether the generation binary is mapped into the
// process. While the binary is on disk it matches file identity, which no
// rename or second name can hide. It also matches the kernel path, which still
// names a binary that was unlinked. Any doubt is an error, not absence.
//
// Known limit: the kernel path is lost when the binary had a second hard link
// or was renamed before it left the generation path. A generation binary that
// someone started by a relative path and then treated that way is not found.
// Cercano starts every host, worker and model host by an absolute path, and
// those are attributed by the saved launch path before this function runs.
func preparedImageMapped(ctx context.Context, generation string, pid int, mapped func(context.Context, int) ([]mappedFile, error)) (bool, error) {
	image := filepath.Join(generation, "cercano")
	paths := map[string]bool{image: true}
	if resolved, err := filepath.EvalSymlinks(generation); err == nil {
		paths[filepath.Join(resolved, "cercano")] = true
	}
	var st syscall.Stat_t
	onDisk := false
	switch err := syscall.Stat(image, &st); err {
	case nil:
		onDisk = true
	case syscall.ENOENT, syscall.ENOTDIR:
	default:
		return false, fmt.Errorf("prepared image identity: %w", err)
	}
	files, err := mapped(ctx, pid)
	if err != nil {
		return false, fmt.Errorf("memory map: %w", err)
	}
	if len(files) == 0 {
		return false, fmt.Errorf("no mapped image")
	}
	present := false
	for _, f := range files {
		if f.Path == "" {
			return false, fmt.Errorf("unnamed mapped file")
		}
		if paths[f.Path] || (onDisk && f.Device == uint64(uint32(st.Dev)) && f.Inode == st.Ino) {
			present = true
		}
	}
	return present, nil
}
