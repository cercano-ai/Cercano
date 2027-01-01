//go:build darwin

package lifetime

import (
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"testing"
	"time"

	"golang.org/x/sys/unix"
)

func TestChild(t *testing.T) {
	mode := os.Getenv("LIFETIME_CHILD")
	if mode == "" {
		return
	}
	// fd 3/4 are anonymous synchronization pipes; lock, if any, is fd 5.
	ready := os.NewFile(3, "ready")
	stop := os.NewFile(4, "stop")
	if mode != "bare" && mode != "execed" {
		o, err := Adopt(os.NewFile(5, "inherited"))
		if err != nil {
			os.Exit(21)
		}
		defer o.Close()
		flags, err := unix.FcntlInt(5, unix.F_GETFD, 0)
		if err != nil || flags&unix.FD_CLOEXEC == 0 {
			os.Exit(22)
		}
		if mode == "exec" {
			// Keep only synchronization across exec; adoption must close the lock.
			for _, fd := range []uintptr{3, 4} {
				if _, err := unix.FcntlInt(fd, unix.F_SETFD, 0); err != nil {
					os.Exit(23)
				}
			}
			os.Setenv("LIFETIME_CHILD", "execed")
			env := os.Environ()
			if err := unix.Exec(os.Args[0], []string{os.Args[0], "-test.run=^TestChild$"}, env); err != nil {
				os.Exit(24)
			}
		}
	}
	if mode == "stdio" {
		var b [1]byte
		if _, err := io.ReadFull(os.Stdin, b[:]); err != nil {
			os.Exit(28)
		}
		if _, err := os.Stdout.Write(b[:]); err != nil {
			os.Exit(29)
		}
		if _, err := os.Stderr.Write(b[:]); err != nil {
			os.Exit(30)
		}
	}
	if _, err := ready.Write([]byte{1}); err != nil {
		os.Exit(26)
	}
	var b [1]byte
	if _, err := io.ReadFull(stop, b[:]); err != nil {
		os.Exit(27)
	}
	os.Exit(0)
}

func file(t *testing.T) (*os.File, string) {
	t.Helper()
	f, err := os.CreateTemp(t.TempDir(), "lock")
	if err != nil {
		t.Fatal(err)
	}
	return f, f.Name()
}
func acquire(t *testing.T, f *os.File) Owner {
	t.Helper()
	o, err := Acquire(f)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { o.Close() })
	return o
}
func check(t *testing.T, path string, want error) {
	t.Helper()
	f, err := os.OpenFile(path, os.O_RDWR, 0)
	if err != nil {
		t.Fatal(err)
	}
	o, err := Acquire(f)
	if err != want {
		if o != nil {
			o.Close()
		} else {
			f.Close()
		}
		t.Fatalf("Acquire = %v, want %v", err, want)
	}
	if o != nil {
		o.Close()
	} else {
		// Failed acquisition leaves the caller's descriptor open.
		if _, err := f.Stat(); err != nil {
			t.Fatal(err)
		}
		f.Close()
	}
}
func TestIndependentOpenAndClose(t *testing.T) {
	f, path := file(t)
	o := acquire(t, f)
	check(t, path, ErrContended)
	unrelated, err := os.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	unrelated.Close()
	check(t, path, ErrContended)
	alias := o
	if err := alias.Close(); err != nil {
		t.Fatal(err)
	}
	o.Close()
	check(t, path, nil)
	if o.Start(exec.Command("unused")) != ErrUncertain {
		t.Fatal("closed Start")
	}
}
func TestInvalidAndFailedStart(t *testing.T) {
	if _, err := Acquire(nil); err != ErrUncertain {
		t.Fatal(err)
	}
	d, err := os.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	defer d.Close()
	if _, err := Acquire(d); err != ErrUncertain {
		t.Fatal(err)
	}
	if _, err := d.Stat(); err != nil {
		t.Fatal("failure consumed file")
	}
	f, path := file(t)
	o := acquire(t, f)
	cmd := exec.Command(filepath.Join(t.TempDir(), "missing"))
	extra, err := os.Open(os.DevNull)
	if err != nil {
		t.Fatal(err)
	}
	defer extra.Close()
	backing := []*os.File{extra, nil, extra}
	previous := backing[:1]
	cmd.ExtraFiles = previous
	if err := o.Start(cmd); err != ErrUncertain {
		t.Fatal(err)
	}
	if len(cmd.ExtraFiles) != 1 || cap(cmd.ExtraFiles) != cap(previous) || &cmd.ExtraFiles[0] != &previous[0] {
		t.Fatal("ExtraFiles slice not restored on failure")
	}
	if backing[0] != extra || backing[1] != nil || backing[2] != extra {
		t.Fatal("borrow leaked into spare capacity on failure")
	}
	if _, err := extra.Stat(); err != nil {
		t.Fatal("Start consumed caller ExtraFile:", err)
	}
	check(t, path, ErrContended)
	o.Close()
	check(t, path, nil)
}

func TestInheritance(t *testing.T) {
	for _, mode := range []string{"hold", "bare", "exec"} {
		t.Run(mode, func(t *testing.T) {
			f, path := file(t)
			o := acquire(t, f)
			rr, rw, err := os.Pipe()
			if err != nil {
				t.Fatal(err)
			}
			sr, sw, err := os.Pipe()
			if err != nil {
				t.Fatal(err)
			}
			defer rr.Close()
			defer rw.Close()
			defer sr.Close()
			defer sw.Close()
			cmd := exec.Command(os.Args[0], "-test.run=^TestChild$")
			cmd.Env = append(os.Environ(), "LIFETIME_CHILD="+mode)
			cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true}
			cmd.ExtraFiles = []*os.File{rw, sr}
			cmd.Stderr = os.Stderr
			if mode == "bare" {
				err = cmd.Start()
			} else {
				err = o.Start(cmd)
			}
			if err != nil {
				t.Fatal(err)
			}
			// Directly recorded child; no asynchronous Wait, no signal after reap.
			reaped := false
			t.Cleanup(func() {
				if !reaped {
					cmd.Process.Kill()
					cmd.Wait()
				}
			})
			rw.Close()
			sr.Close()
			if err := rr.SetReadDeadline(time.Now().Add(10 * time.Second)); err != nil {
				t.Fatal(err)
			}
			var b [1]byte
			if _, err := io.ReadFull(rr, b[:]); err != nil {
				t.Fatalf("child %s: %v", strconv.Itoa(cmd.Process.Pid), err)
			}
			check(t, path, ErrContended)
			o.Close()
			if mode == "hold" {
				check(t, path, ErrContended)
			} else {
				check(t, path, nil)
			}
			sw.Write([]byte{1})
			sw.Close()
			// EOF from process exit is deadline-bounded before synchronous reap. On
			// timeout cleanup kills the still-unreaped, directly recorded child.
			if _, err := rr.Read(b[:]); err != io.EOF {
				t.Fatalf("exit pipe: %v", err)
			}
			err = cmd.Wait()
			reaped = true
			if err != nil {
				t.Fatal(err)
			}
			check(t, path, nil)
		})
	}
}

// These callbacks deliberately are not *os.File: exec must run its stdio
// copying goroutines, including an input callback held across owner closure.
type heldInput struct {
	entered chan struct{}
	release chan struct{}
	once    sync.Once
	reader  io.Reader
}

func (r *heldInput) Read(p []byte) (int, error) {
	r.once.Do(func() { close(r.entered) })
	<-r.release
	return r.reader.Read(p)
}

type callbackOutput struct{ data chan string }

func (w callbackOutput) Write(p []byte) (int, error) {
	w.data <- string(p)
	return len(p), nil
}

func TestCoordinatedStartAndAliasCloses(t *testing.T) {
	for _, mode := range []string{"race", "stdio"} {
		t.Run(mode, func(t *testing.T) {
			f, path := file(t)
			o := acquire(t, f)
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
			cmd := exec.Command(os.Args[0], "-test.run=^TestChild$")
			childMode := "hold"
			if mode == "stdio" {
				childMode = "stdio"
			}
			cmd.Env = append(os.Environ(), "LIFETIME_CHILD="+childMode)
			cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true}
			// A nonempty caller-owned slice with spare capacity must remain identical,
			// including slots outside len: none may retain the borrowed owner file.
			backing := []*os.File{rw, sr, rw, sr, nil, rw}
			previous := backing[:2]
			cmd.ExtraFiles = previous
			input := &heldInput{entered: make(chan struct{}), release: make(chan struct{}), reader: strings.NewReader("x")}
			var release sync.Once
			defer release.Do(func() { close(input.release) })
			out := callbackOutput{make(chan string, 2)}
			stderr := callbackOutput{make(chan string, 2)}
			if mode == "stdio" {
				cmd.Stdin = input
				cmd.Stdout = out
				cmd.Stderr = stderr
			}
			gate := make(chan struct{})
			started := make(chan error, 1)
			go func() { <-gate; started <- o.Start(cmd) }()
			closed := make(chan error, 8)
			launchCloses := func() {
				for i := 0; i < cap(closed); i++ {
					alias := o
					go func() { <-gate; closed <- alias.Close() }()
				}
			}
			if mode == "race" {
				launchCloses()
			}
			close(gate)
			err = <-started
			// Start has returned: only this goroutine owns cmd and reaps the child.
			reaped := false
			if err == nil {
				t.Cleanup(func() {
					if !reaped {
						cmd.Process.Kill()
						cmd.Wait()
					}
				})
			}
			if len(cmd.ExtraFiles) != len(previous) || cap(cmd.ExtraFiles) != cap(previous) || &cmd.ExtraFiles[0] != &previous[0] {
				t.Fatal("ExtraFiles slice not restored")
			}
			want := []*os.File{rw, sr, rw, sr, nil, rw}
			for i := range backing {
				if backing[i] != want[i] {
					t.Fatalf("borrow leaked into backing slot %d", i)
				}
			}
			if mode == "stdio" {
				if err != nil {
					t.Fatal(err)
				}
				select {
				case <-input.entered:
				case <-time.After(10 * time.Second):
					t.Fatal("stdin callback not entered")
				}
				launchCloses()
			}
			for i := 0; i < cap(closed); i++ {
				if e := <-closed; e != nil {
					t.Fatal(e)
				}
			}
			if err != nil {
				if err != ErrUncertain || cmd.Process != nil {
					t.Fatalf("Start = %v, process = %v", err, cmd.Process)
				}
				check(t, path, nil)
				return
			}
			release.Do(func() { close(input.release) })
			rw.Close()
			sr.Close()
			if err := rr.SetReadDeadline(time.Now().Add(10 * time.Second)); err != nil {
				t.Fatal(err)
			}
			var b [1]byte
			if _, err := io.ReadFull(rr, b[:]); err != nil {
				t.Fatal(err)
			}
			// All aliases closed, but the successfully inherited lock is continuous.
			check(t, path, ErrContended)
			if _, err := sw.Write([]byte{1}); err != nil {
				t.Fatal(err)
			}
			sw.Close()
			if _, err := rr.Read(b[:]); err != io.EOF {
				t.Fatalf("exit pipe: %v", err)
			}
			err = cmd.Wait()
			reaped = true
			if err != nil {
				t.Fatal(err)
			}
			if mode == "stdio" {
				for _, output := range []callbackOutput{out, stderr} {
					select {
					case got := <-output.data:
						if got != "x" {
							t.Fatalf("stdio = %q", got)
						}
					default:
						t.Fatal("missing stdio callback")
					}
				}
			}
			check(t, path, nil)
		})
	}
}
