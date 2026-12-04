package desktop

// One driver per user, one agent at the controls.
//
// Several Cercano agent hosts (and several conversations inside one host)
// used to start their own drivers and act on the same desktop at once: focus
// fights, keys landing in the wrong window, and capture stalls while two
// drivers grabbed the screen. Interim answer until the broker exists:
//
//   - shared daemon: the first host starts `cua-driver serve` on a fixed
//     socket under a file lock; every host connects its own MCP proxy to it;
//     the last host to leave stops it. A pinned-version or driver-path
//     change restarts it.
//   - control lease: only one conversation at a time may change the desktop
//     (W/X actions). Looking stays free. The lease renews on every action and
//     expires after an idle period, or at once when its host process is gone.

import (
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"time"
)

// RunDir is the shared computer-use state directory (mode 0700):
// $CERCANO_CU_RUNDIR, else ~/.config/cercano/computer-use. Kept short because
// the driver socket lives here (Unix socket paths are limited to ~104 bytes).
func RunDir() (string, error) {
	dir := os.Getenv("CERCANO_CU_RUNDIR")
	if dir == "" {
		home, err := os.UserHomeDir()
		if err != nil {
			return "", err
		}
		dir = filepath.Join(home, ".config", "cercano", "computer-use")
	}
	if err := os.MkdirAll(filepath.Join(dir, "clients"), 0o700); err != nil {
		return "", err
	}
	if err := os.Chmod(dir, 0o700); err != nil {
		return "", err
	}
	return dir, nil
}

// withFileLock runs fn while holding an exclusive flock on path.
func withFileLock(path string, fn func() error) error {
	f, err := os.OpenFile(path, os.O_CREATE|os.O_RDWR, 0o600)
	if err != nil {
		return err
	}
	defer f.Close()
	if err := syscall.Flock(int(f.Fd()), syscall.LOCK_EX); err != nil {
		return err
	}
	defer syscall.Flock(int(f.Fd()), syscall.LOCK_UN)
	return fn()
}

// processAlive reports whether pid exists. EPERM means it exists but belongs
// to someone else, which still counts as alive.
func processAlive(pid int) bool {
	if pid <= 0 {
		return false
	}
	err := syscall.Kill(pid, 0)
	return err == nil || errors.Is(err, syscall.EPERM)
}

func readInt(path string) int {
	b, err := os.ReadFile(path)
	if err != nil {
		return 0
	}
	n, _ := strconv.Atoi(strings.TrimSpace(string(b)))
	return n
}

func socketAlive(sock string) bool {
	c, err := net.DialTimeout("unix", sock, 500*time.Millisecond)
	if err != nil {
		return false
	}
	c.Close()
	return true
}

// daemonPIDIfOurs returns the pid in the daemon pid file only if that process
// is still the recorded driver binary (guards against pid reuse).
func daemonPIDIfOurs(dir string) int {
	pid := readInt(filepath.Join(dir, "daemon.pid"))
	if !processAlive(pid) {
		return 0
	}
	rec, _ := os.ReadFile(filepath.Join(dir, "daemon.version"))
	fields := strings.SplitN(strings.TrimSpace(string(rec)), " ", 2)
	if len(fields) != 2 {
		return 0
	}
	out, err := exec.Command("/bin/ps", "-o", "comm=", "-p", strconv.Itoa(pid)).Output()
	if err != nil || filepath.Base(strings.TrimSpace(string(out))) != filepath.Base(fields[1]) {
		return 0
	}
	return pid
}

func stopDaemon(dir string) {
	if pid := daemonPIDIfOurs(dir); pid > 0 {
		syscall.Kill(pid, syscall.SIGTERM)
		for i := 0; i < 30 && processAlive(pid); i++ {
			time.Sleep(100 * time.Millisecond)
		}
		if processAlive(pid) {
			syscall.Kill(pid, syscall.SIGKILL)
		}
	}
	for _, f := range []string{"cua.sock", "daemon.pid", "daemon.version"} {
		os.Remove(filepath.Join(dir, f))
	}
}

// ensureSharedDaemon registers this process as a client and returns the
// socket of a running shared daemon for driver, starting it if needed.
func ensureSharedDaemon(dir, driver string) (string, error) {
	sock := filepath.Join(dir, "cua.sock")
	err := withFileLock(filepath.Join(dir, "daemon.lock"), func() error {
		if err := os.WriteFile(filepath.Join(dir, "clients", strconv.Itoa(os.Getpid())), nil, 0o600); err != nil {
			return err
		}
		want := PinnedDriverVersion + " " + driver
		have, _ := os.ReadFile(filepath.Join(dir, "daemon.version"))
		if strings.TrimSpace(string(have)) == want && socketAlive(sock) {
			return nil
		}
		stopDaemon(dir) // stale, crashed, or a different driver/version
		cmd, err := startKeeper(dir, driver, sock)
		if err != nil {
			return err
		}
		exited := make(chan struct{})
		go func() { cmd.Wait(); close(exited) }()
		if err := os.WriteFile(filepath.Join(dir, "daemon.version"), []byte(want+"\n"), 0o600); err != nil {
			return err
		}
		for deadline := time.Now().Add(15 * time.Second); !socketAlive(sock); {
			select {
			case <-exited:
				return fmt.Errorf("computer use: shared driver exited during startup (see %s)", filepath.Join(dir, "daemon.log"))
			case <-time.After(100 * time.Millisecond):
			}
			if time.Now().After(deadline) {
				return fmt.Errorf("computer use: shared driver did not start (see %s)", filepath.Join(dir, "daemon.log"))
			}
		}
		return nil
	})
	return sock, err
}

// keeperScript is the daemon's parent. It holds the write end of the daemon's
// stdin (fd 4), so with --parent-liveness-stdio the daemon exits whenever the
// keeper does. The keeper exits when the daemon dies or when no registered
// agent host is alive any more, so the daemon never outlives its users, even
// if every host crashed without calling Close.
const keeperScript = `
"$CU_DRIVER" serve --embedded --parent-liveness-stdio --socket "$CU_SOCK" --pid-file "$CU_PIDFILE" <&3 3<&- 4>&- &
d=$!
exec 3<&-
while kill -0 "$d" 2>/dev/null; do
  sleep "$CU_KEEPER_SECONDS"
  live=0
  for f in "$CU_DIR"/clients/*; do
    [ -e "$f" ] || continue
    if kill -0 "${f##*/}" 2>/dev/null; then live=1; else rm -f "$f"; fi
  done
  [ "$live" = 1 ] || break
done
kill "$d" 2>/dev/null
exit 0
`

func keeperInterval() string {
	if n, err := strconv.Atoi(os.Getenv("CERCANO_CU_KEEPER_SECONDS")); err == nil && n > 0 {
		return strconv.Itoa(n)
	}
	return "15"
}

func startKeeper(dir, driver, sock string) (*exec.Cmd, error) {
	logf, err := os.OpenFile(filepath.Join(dir, "daemon.log"), os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o600)
	if err != nil {
		return nil, err
	}
	defer logf.Close()
	r, w, err := os.Pipe()
	if err != nil {
		return nil, err
	}
	defer r.Close()
	defer w.Close() // only the keeper may hold it
	cmd := exec.Command("/bin/sh", "-c", keeperScript)
	cmd.Env = append(append(os.Environ(), driverEnv...),
		"CU_DRIVER="+driver, "CU_SOCK="+sock, "CU_PIDFILE="+filepath.Join(dir, "daemon.pid"),
		"CU_DIR="+dir, "CU_KEEPER_SECONDS="+keeperInterval())
	cmd.ExtraFiles = []*os.File{r, w} // fd 3: daemon stdin, fd 4: its write end
	cmd.Stdout, cmd.Stderr = logf, logf
	cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true} // outlives the host that started it
	if err := cmd.Start(); err != nil {
		return nil, fmt.Errorf("computer use: start shared driver: %w", err)
	}
	return cmd, nil
}

// leaveSharedDaemon unregisters this process; the last live client stops the
// daemon. Clients whose process is gone are pruned.
func leaveSharedDaemon(dir string) {
	withFileLock(filepath.Join(dir, "daemon.lock"), func() error {
		os.Remove(filepath.Join(dir, "clients", strconv.Itoa(os.Getpid())))
		entries, _ := os.ReadDir(filepath.Join(dir, "clients"))
		for _, e := range entries {
			pid, _ := strconv.Atoi(e.Name())
			if processAlive(pid) {
				return nil
			}
			os.Remove(filepath.Join(dir, "clients", e.Name()))
		}
		stopDaemon(dir)
		return nil
	})
}

// --- control lease ---

// LeaseIdle is how long a conversation keeps the controls without acting.
// Long enough to cover a slow model turn between actions.
func LeaseIdle() time.Duration {
	if n, err := strconv.Atoi(os.Getenv("CERCANO_COMPUTER_USE_LEASE_SECONDS")); err == nil && n > 0 {
		return time.Duration(n) * time.Second
	}
	return 120 * time.Second
}

type lease struct {
	Owner   string `json:"owner"`    // "<host pid>/<conversation id>"
	HostPID int    `json:"host_pid"` // dead host => lease void
	Renewed int64  `json:"renewed"`  // unix seconds
}

var errLeaseHeld = errors.New("lease held")

// acquireLease takes or renews the controls for owner. On conflict it returns
// errLeaseHeld and the holder.
func acquireLease(dir, owner string, now time.Time) (lease, error) {
	var cur lease
	err := withFileLock(filepath.Join(dir, "control.lock"), func() error {
		path := filepath.Join(dir, "control.json")
		if b, err := os.ReadFile(path); err == nil {
			json.Unmarshal(b, &cur)
		}
		free := cur.Owner == "" || cur.Owner == owner || !processAlive(cur.HostPID) ||
			now.Sub(time.Unix(cur.Renewed, 0)) > LeaseIdle()
		if !free {
			return errLeaseHeld
		}
		cur = lease{Owner: owner, HostPID: os.Getpid(), Renewed: now.Unix()}
		b, _ := json.Marshal(cur)
		tmp := path + ".tmp"
		if err := os.WriteFile(tmp, b, 0o600); err != nil {
			return err
		}
		return os.Rename(tmp, path)
	})
	return cur, err
}

// releaseLease gives up the controls if owner (or, with owner "", any owner
// in this host process) holds them.
func releaseLease(dir, owner string) {
	withFileLock(filepath.Join(dir, "control.lock"), func() error {
		path := filepath.Join(dir, "control.json")
		var cur lease
		if b, err := os.ReadFile(path); err == nil {
			json.Unmarshal(b, &cur)
		}
		if cur.Owner == owner || (owner == "" && cur.HostPID == os.Getpid()) {
			os.Remove(path)
		}
		return nil
	})
}
