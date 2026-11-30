package service

import (
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"syscall"
	"testing"
	"time"
)

// Coexistence fixture ownership is exactly this direct child. No background
// Wait, process enumeration, process-group signals, or signal after reap.
// All cmd stdio must be owned *os.File values (no exec copy goroutines).
type coexistenceChild struct {
	cmd                      *exec.Cmd
	queue                    int
	exited, reaped, signaled bool
	signalErr                error
}

func startCoexistenceChild(cmd *exec.Cmd) (*coexistenceChild, error) {
	for _, stream := range []any{cmd.Stdin, cmd.Stdout, cmd.Stderr} {
		if _, ok := stream.(*os.File); !ok {
			return nil, errors.New("coexistence child requires file stdio")
		}
	}
	q, err := syscall.Kqueue()
	if err != nil {
		return nil, err
	}
	syscall.CloseOnExec(q)
	if err = cmd.Start(); err != nil {
		syscall.Close(q)
		return nil, err
	}
	c := &coexistenceChild{cmd: cmd, queue: q}
	change := syscall.Kevent_t{Ident: uint64(cmd.Process.Pid), Filter: syscall.EVFILT_PROC, Flags: syscall.EV_ADD | syscall.EV_ONESHOT, Fflags: syscall.NOTE_EXIT}
	_, err = syscall.Kevent(q, []syscall.Kevent_t{change}, nil, nil)
	// Even registration failure retains ownership for final signal + explicit
	// uncertain cleanup. Never infer exit from stdout EOF or a failed signal.
	return c, err
}

func (c *coexistenceChild) observeExit(budget time.Duration) error {
	if c.exited {
		return nil
	}
	deadline := time.Now().Add(budget)
	for {
		remaining := time.Until(deadline)
		if remaining <= 0 {
			return os.ErrDeadlineExceeded
		}
		timeout := syscall.NsecToTimespec(remaining.Nanoseconds())
		events := make([]syscall.Kevent_t, 1)
		n, err := syscall.Kevent(c.queue, nil, events, &timeout)
		if err == syscall.EINTR {
			continue
		}
		if err != nil {
			return err
		}
		if n == 0 {
			return os.ErrDeadlineExceeded
		}
		e := events[0]
		if e.Flags&syscall.EV_ERROR != 0 {
			return fmt.Errorf("process event error: %d", e.Data)
		}
		if e.Filter != syscall.EVFILT_PROC || e.Ident != uint64(c.cmd.Process.Pid) || e.Fflags&syscall.NOTE_EXIT == 0 {
			return errors.New("unexpected process event")
		}
		c.exited = true
		return nil
	}
}

func (c *coexistenceChild) finalSignal() error {
	if c.reaped {
		return errors.New("refusing signal after reap")
	}
	if !c.signaled {
		c.signaled = true
		c.signalErr = c.cmd.Process.Kill()
	}
	return c.signalErr
}

func (c *coexistenceChild) reap() error {
	if !c.exited || c.reaped || !c.signaled {
		return errors.New("reap requires observed exit and final signal")
	}
	c.reaped = true
	return c.cmd.Wait() // sole reap, after NOTE_EXIT; file stdio has no copy waits
}

func (c *coexistenceChild) cleanup(budget time.Duration) error {
	defer func() {
		if c.queue >= 0 {
			syscall.Close(c.queue)
			c.queue = -1
		}
	}()
	if c.reaped {
		return nil
	}
	signalErr := c.finalSignal()
	if err := c.observeExit(budget); err != nil {
		// Do not enter an unbounded Wait on uncertain exit. A kernel-stuck child
		// may remain unreaped; this is an explicit cleanup failure, not quiescence.
		return fmt.Errorf("owned direct-child cleanup uncertain (not reaped): %w", errors.Join(signalErr, err))
	}
	err := c.reap()
	var exit *exec.ExitError
	if errors.As(err, &exit) {
		err = nil
	} // expected cleanup SIGKILL
	return errors.Join(signalErr, err)
}

func TestCoexistenceSyntheticChild(t *testing.T) {
	if os.Getenv("CU_COEXISTENCE_CHILD") != "1" {
		return
	}
	_ = os.Stdout.Close()
	var b [1]byte
	_, _ = os.Stdin.Read(b[:]) // remains alive after stdout EOF until release/kill
	os.Exit(0)
}

func TestCoexistenceEOFExitObservation(t *testing.T) {
	for _, kill := range []bool{false, true} {
		name := "controlled-exit"
		if kill {
			name = "timeout-cleanup"
		}
		t.Run(name, func(t *testing.T) {
			rr, rw, err := os.Pipe()
			if err != nil {
				t.Fatal(err)
			}
			defer rr.Close()
			defer rw.Close()
			sr, sw, err := os.Pipe()
			if err != nil {
				t.Fatal(err)
			}
			defer sr.Close()
			defer sw.Close()
			cmd := exec.Command(os.Args[0], "-test.run=^TestCoexistenceSyntheticChild$")
			cmd.Env = append(os.Environ(), "CU_COEXISTENCE_CHILD=1")
			cmd.Stdin, cmd.Stdout, cmd.Stderr = sr, rw, os.Stderr
			child, err := startCoexistenceChild(cmd)
			if child != nil {
				defer func() {
					if e := child.cleanup(3 * time.Second); e != nil {
						t.Error(e)
					}
				}()
			}
			if err != nil {
				t.Fatal(err)
			}
			rw.Close()
			sr.Close()
			if err = rr.SetReadDeadline(time.Now().Add(3 * time.Second)); err != nil {
				t.Fatal(err)
			}
			var b [1]byte
			if n, e := rr.Read(b[:]); n != 0 || e != io.EOF {
				t.Fatalf("EOF: %d %v", n, e)
			}
			if e := child.observeExit(20 * time.Millisecond); !errors.Is(e, os.ErrDeadlineExceeded) {
				t.Fatalf("EOF is not exit: %v", e)
			}
			if child.reaped {
				t.Fatal("reaped live child")
			}
			if kill {
				if e := child.cleanup(3 * time.Second); e != nil {
					t.Fatal(e)
				}
				// cleanup closed the queue; deferred cleanup is safe after reap.
			} else {
				sw.Close()
				if e := child.observeExit(3 * time.Second); e != nil {
					t.Fatal(e)
				}
				if e := child.finalSignal(); e != nil {
					t.Fatal(e)
				}
				if e := child.reap(); e != nil {
					t.Fatal(e)
				}
			}
			if !child.reaped {
				t.Fatal("child not reaped")
			}
			if e := child.finalSignal(); e == nil {
				t.Fatal("signal allowed after reap")
			}
		})
	}
}
