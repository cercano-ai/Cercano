package mcpstdio

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"strconv"
	"syscall"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

// Test helpers are this test executable only, never a driver/native endpoint.
func TestMain(m *testing.M) {
	if len(os.Args) > 1 && os.Args[1] == "descendant" {
		for {
			time.Sleep(time.Hour)
		}
	}
	if len(os.Args) > 1 && os.Args[1] == "mcp" {
		if len(os.Args) != 5 || os.Args[2] != "--embedded" || os.Args[3] != "--socket" {
			os.Exit(2)
		}
		stderrInfo, stderrErr := os.Stderr.Stat()
		nullInfo, nullErr := os.Stat(os.DevNull)
		if stderrErr != nil || nullErr != nil || !os.SameFile(stderrInfo, nullInfo) {
			os.Exit(2)
		}
		fmt.Fprintln(os.Stderr, "private-stderr-sentinel")
		exe, _ := os.Executable()
		child := exec.Command(exe, "descendant")
		if child.Start() != nil {
			os.Exit(2)
		}
		s := mcp.NewServer(&mcp.Implementation{Name: "fake", Version: "1"}, nil)
		s.AddTool(&mcp.Tool{Name: "get_window_state", InputSchema: map[string]any{"type": "object"}}, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
			return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: strconv.Itoa(child.Process.Pid)}}}, nil
		})
		session, err := s.Connect(context.Background(), &mcp.StdioTransport{}, nil)
		if err != nil {
			os.Exit(2)
		}
		session.Wait()
		os.Exit(0)
	}
	os.Exit(m.Run())
}
func TestOwnedGroupAndUnrelatedSurvival(t *testing.T) {
	exe, err := os.Executable()
	if err != nil {
		t.Fatal("test executable")
	}
	unrelated := exec.Command(exe, "descendant")
	if unrelated.Start() != nil {
		t.Fatal("unrelated start")
	}
	defer func() { unrelated.Process.Kill(); unrelated.Wait() }()
	e, err := NewProcess(context.Background(), exe, "/unused-fake-socket", limits())
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	raw, err := e.CallTool(context.Background(), "get_window_state", []byte(`{}`), 4096)
	if err != nil {
		t.Fatal(err)
	}
	var result struct{ Content []struct{ Text string } }
	if json.Unmarshal(raw, &result) != nil || len(result.Content) != 1 {
		t.Fatal("fake result")
	}
	pid, err := strconv.Atoi(result.Content[0].Text)
	if err != nil {
		t.Fatal("fake pid")
	}
	queue, err := syscall.Kqueue()
	if err != nil {
		t.Fatal("kqueue")
	}
	defer syscall.Close(queue)
	change := syscall.Kevent_t{Ident: uint64(pid), Filter: syscall.EVFILT_PROC, Flags: syscall.EV_ADD | syscall.EV_ONESHOT, Fflags: syscall.NOTE_EXIT}
	if _, err = syscall.Kevent(queue, []syscall.Kevent_t{change}, nil, nil); err != nil {
		t.Fatal("register descendant")
	}
	if e.Close() != nil {
		t.Fatal("close")
	}
	events := make([]syscall.Kevent_t, 1)
	timeout := syscall.Timespec{Sec: 2}
	if n, err := syscall.Kevent(queue, nil, events, &timeout); err != nil || n != 1 {
		t.Fatal("descendant did not exit")
	}
	if unrelated.Process.Signal(syscall.Signal(0)) != nil {
		t.Fatal("unrelated child killed")
	}
}
