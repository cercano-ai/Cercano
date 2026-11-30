package mcpstdio

import (
	"context"
	"errors"
	"os/exec"
	"sync"
	"syscall"
)

// NewProcess starts only the explicitly configured executable and socket.
// Environment must include the three exact opt-out assignments documented by
// LaunchConfig; an empty environment returns ErrConfig before factory or spawn.
// It performs no discovery, daemon start, reconnect, or direct-mode fallback.
func NewProcess(ctx context.Context, config LaunchConfig, limits Limits) (*Exchange, error) {
	return newProcess(ctx, config, limits, processFactory)
}

func processFactory(config LaunchConfig) Factory {
	return func(ctx context.Context) (*Child, error) {
		if ctx.Err() != nil {
			return nil, ErrExchange
		}
		cmd := exec.Command(config.Executable, "mcp", "--embedded", "--socket", config.Socket)
		cmd.Env = config.Environment
		cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
		// nil directs stderr to os.DevNull without a copying goroutine.
		cmd.Stderr = nil
		in, err := cmd.StdinPipe()
		if err != nil {
			return nil, ErrExchange
		}
		out, err := cmd.StdoutPipe()
		if err != nil {
			in.Close()
			return nil, ErrExchange
		}
		if err = cmd.Start(); err != nil {
			in.Close()
			out.Close()
			return nil, ErrExchange
		}
		// Observe exit without reaping. Kill the owned group while the leader PID
		// is still reserved, then reap exactly once. This avoids signaling a reused
		// PID/group after Wait, including when the leader exits before descendants.
		var once sync.Once
		var killErr error
		terminate := func() error {
			once.Do(func() {
				killErr = syscall.Kill(-cmd.Process.Pid, syscall.SIGKILL)
				if errors.Is(killErr, syscall.ESRCH) {
					killErr = nil
				}
			})
			return killErr
		}
		reap := func() error {
			err := cmd.Wait()
			// A nonzero exit status is not a failure to reap the owned leader.
			var status *exec.ExitError
			if errors.As(err, &status) {
				return nil
			}
			return err
		}
		queue, queueErr := syscall.Kqueue()
		if queueErr == nil {
			syscall.CloseOnExec(queue)
			change := syscall.Kevent_t{Ident: uint64(cmd.Process.Pid), Filter: syscall.EVFILT_PROC, Flags: syscall.EV_ADD | syscall.EV_ONESHOT, Fflags: syscall.NOTE_EXIT}
			_, queueErr = syscall.Kevent(queue, []syscall.Kevent_t{change}, nil, nil)
		}
		if queueErr != nil {
			if queue >= 0 {
				syscall.Close(queue)
			}
			terminate()
			// Keep reaping in New's sole reaper, under its bounded Close.
			return &Child{Stdin: in, Stdout: out, Wait: func() error { _ = reap(); return ErrExchange }, Terminate: terminate}, nil
		}
		wait := func() error {
			events := make([]syscall.Kevent_t, 1)
			var observeErr error
			for {
				_, err := syscall.Kevent(queue, nil, events, nil)
				if err == syscall.EINTR {
					continue
				}
				observeErr = err
				break
			}
			terminate()
			syscall.Close(queue)
			return errors.Join(observeErr, reap())
		}
		return &Child{Stdin: in, Stdout: out, Wait: wait, Terminate: terminate}, nil
	}
}
