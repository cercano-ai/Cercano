package desktop

import (
	"context"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

// TestMain keeps every test (live ones included) out of the user's real run
// directory, and lets the test binary stand in for `cua-driver serve`.
func TestMain(m *testing.M) {
	if os.Getenv("CERCANO_FAKE_CUA_DRIVER") == "1" {
		fakeServe(os.Args[1:])
		return
	}
	if os.Getenv("CERCANO_CU_RUNDIR") == "" {
		dir, _ := os.MkdirTemp("/tmp", "cu-test-")
		os.Setenv("CERCANO_CU_RUNDIR", dir)
		code := m.Run()
		os.RemoveAll(dir)
		os.Exit(code)
	}
	os.Exit(m.Run())
}

// fakeServe imitates the daemon: pid file, a listening socket, exit on TERM.
func fakeServe(args []string) {
	var sock, pidFile string
	parentLiveness := false
	for i := 0; i < len(args); i++ {
		if args[i] == "--parent-liveness-stdio" {
			parentLiveness = true
		}
		if i+1 >= len(args) {
			break
		}
		switch args[i] {
		case "--socket":
			sock = args[i+1]
		case "--pid-file":
			pidFile = args[i+1]
		}
	}
	os.WriteFile(pidFile, []byte(strconv.Itoa(os.Getpid())), 0o600)
	if parentLiveness {
		go func() { // like the real driver: stdin EOF means the parent is gone
			io.Copy(io.Discard, os.Stdin)
			os.Remove(sock)
			os.Exit(0)
		}()
	}
	l, err := net.Listen("unix", sock)
	if err != nil {
		os.Exit(3)
	}
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			c.Close()
		}
	}()
	sig := make(chan os.Signal, 1)
	signal.Notify(sig, syscall.SIGTERM)
	<-sig
	l.Close()
	os.Remove(sock)
}

func TestSharedDaemonStartReuseRestartStop(t *testing.T) {
	dir, _ := os.MkdirTemp("/tmp", "cu-sh-") // short: socket path limit
	defer os.RemoveAll(dir)
	t.Setenv("CERCANO_CU_RUNDIR", dir)
	t.Setenv("CERCANO_FAKE_CUA_DRIVER", "1")
	if _, err := RunDir(); err != nil {
		t.Fatal(err)
	}
	self, _ := os.Executable()

	sock, err := ensureSharedDaemon(dir, self)
	if err != nil || !socketAlive(sock) {
		t.Fatalf("start: %v", err)
	}
	pid1 := daemonPIDIfOurs(dir)
	if pid1 == 0 {
		t.Fatal("daemon pid not recorded")
	}
	// A second join reuses it.
	if _, err := ensureSharedDaemon(dir, self); err != nil || daemonPIDIfOurs(dir) != pid1 {
		t.Fatalf("reuse: err=%v pid %d -> %d", err, pid1, daemonPIDIfOurs(dir))
	}
	// A different pinned version restarts it.
	os.WriteFile(filepath.Join(dir, "daemon.version"), []byte("0.0.1 "+self+"\n"), 0o600)
	if _, err := ensureSharedDaemon(dir, self); err != nil {
		t.Fatal(err)
	}
	pid2 := daemonPIDIfOurs(dir)
	if pid2 == 0 || pid2 == pid1 || processAlive(pid1) {
		t.Fatalf("restart on version change: old %d alive=%v, new %d", pid1, processAlive(pid1), pid2)
	}
	// Another live client keeps it running when we leave...
	other := filepath.Join(dir, "clients", "1") // launchd: always alive
	os.WriteFile(other, nil, 0o600)
	leaveSharedDaemon(dir)
	if !socketAlive(sock) {
		t.Fatal("daemon stopped while another client was registered")
	}
	// ...and the last one out stops it; dead clients are pruned.
	os.Remove(other)
	os.WriteFile(filepath.Join(dir, "clients", "999999"), nil, 0o600) // dead pid
	ensureSharedDaemon(dir, self)
	leaveSharedDaemon(dir)
	for i := 0; i < 30 && processAlive(pid2); i++ {
		time.Sleep(100 * time.Millisecond)
	}
	if socketAlive(sock) || processAlive(pid2) {
		t.Fatal("last client out did not stop the daemon")
	}
}

// The keeper stops the daemon once no registered host is alive, even if no
// host ever calls Close (crash, kill -9).
func TestKeeperStopsDaemonWhenHostsAreGone(t *testing.T) {
	dir, _ := os.MkdirTemp("/tmp", "cu-kp-")
	defer os.RemoveAll(dir)
	t.Setenv("CERCANO_CU_RUNDIR", dir)
	t.Setenv("CERCANO_FAKE_CUA_DRIVER", "1")
	t.Setenv("CERCANO_CU_KEEPER_SECONDS", "1")
	RunDir()
	self, _ := os.Executable()
	sock, err := ensureSharedDaemon(dir, self)
	if err != nil {
		t.Fatal(err)
	}
	pid := daemonPIDIfOurs(dir)
	// Replace our registration with a host that is about to die.
	host := exec.Command("/bin/sleep", "2")
	host.Start()
	os.Remove(filepath.Join(dir, "clients", strconv.Itoa(os.Getpid())))
	os.WriteFile(filepath.Join(dir, "clients", strconv.Itoa(host.Process.Pid)), nil, 0o600)
	time.Sleep(1500 * time.Millisecond)
	if !socketAlive(sock) {
		t.Fatal("daemon stopped while a host was alive")
	}
	host.Wait()
	for i := 0; i < 50 && (socketAlive(sock) || processAlive(pid)); i++ {
		time.Sleep(100 * time.Millisecond)
	}
	if socketAlive(sock) || processAlive(pid) {
		t.Fatal("daemon outlived every host")
	}
}

func TestLease(t *testing.T) {
	dir := t.TempDir()
	now := time.Now()
	if _, err := acquireLease(dir, "A", now); err != nil {
		t.Fatal(err)
	}
	if _, err := acquireLease(dir, "A", now.Add(time.Second)); err != nil {
		t.Fatalf("renew: %v", err)
	}
	holder, err := acquireLease(dir, "B", now.Add(2*time.Second))
	if err != errLeaseHeld || holder.Owner != "A" {
		t.Fatalf("B while A holds: %v %+v", err, holder)
	}
	if _, err := acquireLease(dir, "B", now.Add(LeaseIdle()+2*time.Second)); err != nil {
		t.Fatalf("B after A idled out: %v", err)
	}
	releaseLease(dir, "A") // not the holder: no effect
	if _, err := acquireLease(dir, "A", now.Add(LeaseIdle()+3*time.Second)); err != errLeaseHeld {
		t.Fatalf("A after B took over: %v", err)
	}
	releaseLease(dir, "B")
	if _, err := acquireLease(dir, "A", now.Add(LeaseIdle()+4*time.Second)); err != nil {
		t.Fatalf("A after B released: %v", err)
	}
	// A dead host's lease is void at once.
	os.WriteFile(filepath.Join(dir, "control.json"), []byte(`{"owner":"C","host_pid":999999,"renewed":`+strconv.FormatInt(now.Unix(), 10)+`}`), 0o600)
	if _, err := acquireLease(dir, "A", now); err != nil {
		t.Fatalf("dead holder: %v", err)
	}
}

// Two conversations: looking is free for both, acting is exclusive, release
// hands over, and each gets its own driver session label.
func TestExecuteLeaseAndIsolation(t *testing.T) {
	t.Setenv("CERCANO_CU_RUNDIR", t.TempDir())
	s := NewSession("/nonexistent/cua-driver")
	labels := map[string]bool{}
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		labels[fmt.Sprint(args["session"])] = true
		return &mcp.CallToolResult{StructuredContent: map[string]any{"snapshot_id": "s00000001"}}, nil
	}
	ctx := context.Background()
	a, b := "100/conv-a", "100/conv-b"
	do := func(owner, action string) Result {
		r, err := s.Execute(ctx, Request{Action: action, Owner: owner, PID: 1, WindowID: 2, Keys: []string{"a"}, NoReadback: true})
		if err != nil {
			t.Fatalf("%s %s: %v", owner, action, err)
		}
		return r
	}
	if r := do(a, "key"); r.Refused {
		t.Fatalf("A key: %s", r.Text)
	}
	if r := do(b, "screenshot"); r.Refused {
		t.Fatalf("B may look while A acts: %s", r.Text)
	}
	if r := do(b, "key"); !r.Refused || !strings.Contains(r.Text, "another conversation") {
		t.Fatalf("B must wait for A: %+v", r)
	}
	do(a, "release")
	if r := do(b, "key"); r.Refused {
		t.Fatalf("B after A released: %s", r.Text)
	}
	if len(labels) != 2 || labels[sessionLabel] {
		t.Fatalf("want one distinct driver session per conversation, got %v", labels)
	}
	s.Close()
	if r := do(a, "key"); r.Refused {
		t.Fatalf("Close releases this host's lease: %s", r.Text)
	}
}

// After input on an observed window, a diff read is attached and row validity
// follows it.
func TestReadback(t *testing.T) {
	t.Setenv("CERCANO_CU_RUNDIR", t.TempDir())
	s := NewSession("/nonexistent/cua-driver")
	reply := ""
	status := ""
	reads := 0
	var lastArgs map[string]any
	s.callHook = func(tool string, args map[string]any) (*mcp.CallToolResult, error) {
		if tool != "get_window_state" {
			return &mcp.CallToolResult{StructuredContent: map[string]any{"effect": "unverifiable"}}, nil
		}
		reads++
		lastArgs = args
		text := fmt.Sprintf("snapshot_id=s%08x\n%s", reads, reply)
		if reads == 1 {
			text = "snapshot_id=s00000001\n- [0] AXWindow \"Doc\"\n  - [1] AXButton \"OK\""
		}
		return &mcp.CallToolResult{
			Content:           []mcp.Content{&mcp.TextContent{Text: text}},
			StructuredContent: map[string]any{"snapshot_id": fmt.Sprintf("s%08x", reads), "since_status": status},
		}, nil
	}
	ctx := context.Background()
	first, _ := s.Execute(ctx, Request{Action: "screenshot", PID: 1, WindowID: 2, Query: "OK", MaxElements: 50})

	reply = "~ [1] AXButton \"OK\" (pressed)"
	r, _ := s.Execute(ctx, Request{Action: "click", PID: 1, WindowID: 2, Element: n(1), Snapshot: first.Snapshot})
	if !strings.Contains(r.Text, "(after: changes") || !strings.Contains(r.Text, "(pressed)") {
		t.Fatalf("diff not attached: %s", r.Text)
	}
	if lastArgs["since"] != "s00000001" || lastArgs["query"] != "OK" || lastArgs["max_elements"] != 50 || lastArgs["include_screenshot"] != false {
		t.Fatalf("diff read must repeat the read's scope: %#v", lastArgs)
	}
	// Rows kept their numbers: the original snapshot id is still accepted.
	if _, err := s.Execute(ctx, Request{Action: "click", PID: 1, WindowID: 2, Element: n(1), Snapshot: first.Snapshot, NoReadback: true}); err != nil {
		t.Fatalf("unchanged rows rejected: %v", err)
	}

	reply = "reindexed: [3]->[4]\n+ [3] AXSheet"
	s.Execute(ctx, Request{Action: "key", PID: 1, WindowID: 2, Keys: []string{"cmd+s"}})
	if _, err := s.Execute(ctx, Request{Action: "click", PID: 1, WindowID: 2, Element: n(1), Snapshot: first.Snapshot}); err == nil || !strings.Contains(err.Error(), "renumbered") {
		t.Fatalf("old rows must be refused after a reindex: %v", err)
	}

	status, reply = "fallback: scope mismatch", "- [0] AXWindow \"Doc\"\n..."
	r, _ = s.Execute(ctx, Request{Action: "type", PID: 1, WindowID: 2, Text: "x"})
	if !strings.Contains(r.Text, "take a screenshot") {
		t.Fatalf("fallback must ask for a screenshot: %s", r.Text)
	}

	status, reply = "", "no change since s00000005; focused element is [2]"
	r, _ = s.Execute(ctx, Request{Action: "key", PID: 1, WindowID: 2, Keys: []string{"7"}})
	if !strings.Contains(r.Text, "no change since") || !strings.Contains(r.Text, "probably did not land") {
		t.Fatalf("no-change must be surfaced: %s", r.Text)
	}

	before := reads
	s.Execute(ctx, Request{Action: "key", PID: 1, WindowID: 2, Keys: []string{"7"}, NoReadback: true})
	s.Execute(ctx, Request{Action: "key", PID: 1, WindowID: 3, Keys: []string{"7"}}) // never observed
	if reads != before {
		t.Fatalf("no readback when opted out or window never observed (%d reads)", reads-before)
	}
}
