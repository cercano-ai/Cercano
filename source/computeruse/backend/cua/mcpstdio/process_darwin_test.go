package mcpstdio

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"reflect"
	"sort"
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
			text := strconv.Itoa(child.Process.Pid)
			if os.Args[4] == "/unused-explicit-fake-socket" {
				state, err := json.Marshal(struct{ Args, Environment []string }{os.Args[1:], os.Environ()})
				if err != nil {
					return nil, err
				}
				text = string(state)
			}
			return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: text}}}, nil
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
	e, err := NewProcess(context.Background(), LaunchConfig{Executable: exe, Socket: "/unused-fake-socket", Environment: optOutEnvironment()}, limits())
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

func TestExplicitProcessLaunch(t *testing.T) {
	t.Setenv("MCPSTDIO_PARENT_SENTINEL", "must-not-inherit")
	t.Setenv("MCPSTDIO_SETTING", "parent-conflict")
	t.Setenv("CUA_DRIVER_RS_TELEMETRY_ENABLED", "true")
	t.Setenv("DO_NOT_TRACK", "0")
	t.Setenv("CUA_DRIVER_RS_UPDATE_CHECK", "true")
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	for _, tc := range []struct {
		name string
		env  []string
	}{
		{"explicit", append(optOutEnvironment(), "MCPSTDIO_SETTING=child=value", "MCPSTDIO_EMPTY=")},
		{"controls only", optOutEnvironment()},
	} {
		t.Run(tc.name, func(t *testing.T) {
			expected := append([]string{}, tc.env...)
			config := LaunchConfig{Executable: exe, Socket: "/unused-explicit-fake-socket", Environment: tc.env}
			e, err := NewProcess(context.Background(), config, limits())
			if err != nil {
				t.Fatal(err)
			}
			defer e.Close()
			if !reflect.DeepEqual(tc.env, expected) {
				t.Fatal("launch changed caller environment")
			}
			if len(tc.env) > 0 {
				tc.env[0] = "MCPSTDIO_SETTING=mutated"
			}
			raw, err := e.CallTool(context.Background(), "get_window_state", []byte(`{}`), 4096)
			if err != nil {
				t.Fatal(err)
			}
			var result struct{ Content []struct{ Text string } }
			if json.Unmarshal(raw, &result) != nil || len(result.Content) != 1 {
				t.Fatal("fake launch result")
			}
			var state struct{ Args, Environment []string }
			if json.Unmarshal([]byte(result.Content[0].Text), &state) != nil {
				t.Fatal("fake launch state")
			}
			if !reflect.DeepEqual(state.Args, []string{"mcp", "--embedded", "--socket", config.Socket}) {
				t.Fatalf("args: %q", state.Args)
			}
			sort.Strings(state.Environment)
			sort.Strings(expected)
			if len(state.Environment) != len(expected) || (len(expected) > 0 && !reflect.DeepEqual(state.Environment, expected)) {
				t.Fatalf("environment: got %q want %q", state.Environment, expected)
			}
			if err := e.Close(); err != nil {
				t.Fatal(err)
			}
		})
	}
}
