//go:build darwin

// Command cupilot is a DEVELOPMENT pilot harness for the computer-use effort.
//
// It is not the broker, not a product entry point, and enforces none of the
// broker's authorization model. It exists so a developer can drive the real
// branch code against a real Cua driver on their own Mac, one slice at a time.
//
// Two paths are kept deliberately separate:
//
//   - product path: commands that go through the branch's own code
//     (backend/cua + backend/cua/mcpstdio). Today: `observe`.
//   - dev path: a raw MCP client for exploring Cua tools the branch does not
//     wrap yet (`tools`, `windows`, `call`). Output from this path proves
//     nothing about the product code.
//
// Each invocation starts a private `cua-driver serve --embedded` daemon on a
// socket in a fresh 0700 directory and stops it on exit. In embedded mode the
// driver uses the macOS privacy grants (Accessibility, Screen Recording) of the
// app that launched the daemon, normally the terminal. `doctor` reports them.
package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"time"

	"cercano/source/computeruse/backend/cua"
	"cercano/source/computeruse/backend/cua/mcpstdio"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

var driverEnv = []string{
	mcpstdio.TelemetryDisabledEnv,
	mcpstdio.DoNotTrackEnv,
	mcpstdio.UpdateCheckDisabledEnv,
}

func usage() {
	fmt.Fprint(os.Stderr, `cupilot — computer-use pilot harness (development only)

usage: cupilot [flags] <command> [args]

commands:
  daemon                       run the driver daemon in the foreground on -socket (for remote use)
  doctor                       driver path/version, permissions, screen size
  observe <pid> <window_id>    PRODUCT PATH: one window snapshot through backend/cua;
                               writes screenshot.png, tree.md, observation.json to -out
  tools                        DEV: list driver tools
  windows [pid]                DEV: list_windows (optionally for one pid)
  call <tool> [json-args]      DEV: raw tool call; images are saved to -out
  shell                        read commands from stdin, one daemon for all of them

flags:
`)
	flag.PrintDefaults()
}

type pilot struct {
	driver  string
	runDir  string
	socket  string
	outDir  string
	daemon  *exec.Cmd
	dev     *mcp.ClientSession
	saveSeq int
}

func main() {
	driver := flag.String("driver", os.Getenv("CUA_DRIVER"), "pinned cua-driver executable (default: $CUA_DRIVER; pilot.sh sets it)")
	socket := flag.String("socket", "", "use an already-running driver daemon at this socket (e.g. an SSH-forwarded remote one) instead of starting a private one")
	out := flag.String("out", "pilot-out", "directory for screenshots and observation output")
	keep := flag.Bool("keep", false, "keep the private run directory (daemon log) after exit")
	flag.Usage = usage
	flag.Parse()
	if flag.NArg() == 0 {
		usage()
		os.Exit(2)
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	p := &pilot{outDir: *out}
	code := 0
	if flag.Arg(0) == "daemon" {
		if err := p.runDaemon(ctx, *driver, *socket); err != nil {
			fmt.Fprintln(os.Stderr, "cupilot:", err)
			os.Exit(1)
		}
		return
	}
	if err := p.start(ctx, *driver, *socket); err != nil {
		fmt.Fprintln(os.Stderr, "cupilot:", err)
		code = 1
	} else {
		if flag.Arg(0) == "shell" {
			p.shell(ctx)
		} else if err := p.dispatch(ctx, flag.Args()); err != nil {
			fmt.Fprintln(os.Stderr, "cupilot:", err)
			code = 1
		}
	}
	p.stop(*keep)
	os.Exit(code)
}

// findDriver deliberately has no fallbacks: the pilot must exercise the pinned
// driver Cercano ships (release/cua/cua-driver.lock.json), never whatever
// copy some other app happens to have installed.
func findDriver(explicit string) (string, error) {
	if explicit == "" {
		return "", errors.New("no driver: set -driver or $CUA_DRIVER (pilot.sh fetches the pinned one)")
	}
	path, err := filepath.Abs(explicit)
	if err != nil {
		return "", err
	}
	if st, err := os.Stat(path); err != nil || st.IsDir() {
		return "", fmt.Errorf("driver not found at %s", path)
	}
	return path, nil
}

// runDaemon keeps a driver daemon on a stable socket until interrupted, so
// clients (local or through an SSH-forwarded socket) can attach with -socket.
func (p *pilot) runDaemon(ctx context.Context, explicit, socket string) error {
	driver, err := findDriver(explicit)
	if err != nil {
		return err
	}
	if socket == "" {
		return errors.New("daemon needs -socket")
	}
	if err := os.MkdirAll(filepath.Dir(socket), 0o700); err != nil {
		return err
	}
	_ = os.Remove(socket)
	cmd := exec.CommandContext(ctx, driver, "serve", "--embedded",
		"--socket", socket, "--pid-file", socket+".pid")
	cmd.Env = append(os.Environ(), driverEnv...)
	cmd.Stdout, cmd.Stderr = os.Stdout, os.Stderr
	cmd.Cancel = func() error { return cmd.Process.Signal(syscall.SIGTERM) }
	cmd.WaitDelay = 3 * time.Second
	fmt.Fprintf(os.Stderr, "driver daemon on %s (ctrl-C to stop)\n", socket)
	err = cmd.Run()
	if ctx.Err() != nil {
		return nil
	}
	return err
}

func (p *pilot) start(ctx context.Context, explicit, socket string) error {
	driver, err := findDriver(explicit)
	if err != nil {
		return err
	}
	p.driver = driver
	if socket != "" {
		// Attach to an existing daemon; we neither start nor stop it.
		if _, err := os.Stat(socket); err != nil {
			return fmt.Errorf("no daemon socket at %s", socket)
		}
		p.socket = socket
		return nil
	}
	// Unix socket paths are limited to ~104 bytes on macOS; keep it short.
	p.runDir, err = os.MkdirTemp("/tmp", "cupilot-")
	if err != nil {
		return err
	}
	if err := os.Chmod(p.runDir, 0o700); err != nil {
		return err
	}
	p.socket = filepath.Join(p.runDir, "cua.sock")

	logf, err := os.Create(filepath.Join(p.runDir, "daemon.log"))
	if err != nil {
		return err
	}
	p.daemon = exec.Command(driver, "serve", "--embedded",
		"--socket", p.socket, "--pid-file", filepath.Join(p.runDir, "cua.pid"))
	p.daemon.Env = append(os.Environ(), driverEnv...)
	p.daemon.Stdout, p.daemon.Stderr = logf, logf
	p.daemon.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
	if err := p.daemon.Start(); err != nil {
		return fmt.Errorf("start driver daemon: %w", err)
	}
	exited := make(chan error, 1)
	go func() { exited <- p.daemon.Wait(); logf.Close() }()

	deadline := time.Now().Add(15 * time.Second)
	for {
		if _, err := os.Stat(p.socket); err == nil {
			break
		}
		select {
		case err := <-exited:
			p.daemon = nil
			return fmt.Errorf("driver daemon exited early (%v); log: %s", err, filepath.Join(p.runDir, "daemon.log"))
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(100 * time.Millisecond):
		}
		if time.Now().After(deadline) {
			return fmt.Errorf("driver socket did not appear; log: %s", filepath.Join(p.runDir, "daemon.log"))
		}
	}
	return nil
}

func (p *pilot) stop(keep bool) {
	if p.dev != nil {
		p.dev.Close()
	}
	if p.daemon != nil && p.daemon.Process != nil {
		_ = syscall.Kill(-p.daemon.Process.Pid, syscall.SIGTERM)
		time.Sleep(300 * time.Millisecond)
		_ = syscall.Kill(-p.daemon.Process.Pid, syscall.SIGKILL)
	}
	if keep {
		fmt.Fprintln(os.Stderr, "run dir kept:", p.runDir)
	} else if p.runDir != "" {
		os.RemoveAll(p.runDir)
	}
}

func (p *pilot) mcpCommand() *exec.Cmd {
	cmd := exec.Command(p.driver, "mcp", "--embedded", "--socket", p.socket)
	cmd.Env = append([]string{}, driverEnv...)
	return cmd
}

// devSession is the raw MCP client used only by DEV commands.
func (p *pilot) devSession(ctx context.Context) (*mcp.ClientSession, error) {
	if p.dev != nil {
		return p.dev, nil
	}
	client := mcp.NewClient(&mcp.Implementation{Name: "cupilot-dev", Version: "0"}, nil)
	s, err := client.Connect(ctx, &mcp.CommandTransport{Command: p.mcpCommand()}, nil)
	if err != nil {
		return nil, fmt.Errorf("connect dev MCP client: %w", err)
	}
	p.dev = s
	return s, nil
}

func (p *pilot) shell(ctx context.Context) {
	fmt.Fprintln(os.Stderr, "cupilot shell — one driver daemon for this session; 'help' for commands, ctrl-D to exit")
	sc := bufio.NewScanner(os.Stdin)
	sc.Buffer(make([]byte, 1<<20), 1<<20)
	for {
		fmt.Fprint(os.Stderr, "cupilot> ")
		if !sc.Scan() || ctx.Err() != nil {
			fmt.Fprintln(os.Stderr)
			return
		}
		args := splitArgs(sc.Text())
		if len(args) == 0 {
			continue
		}
		if args[0] == "exit" || args[0] == "quit" {
			return
		}
		if err := p.dispatch(ctx, args); err != nil {
			fmt.Fprintln(os.Stderr, "error:", err)
		}
	}
}

// splitArgs splits on spaces, keeping a trailing JSON object (for `call`) intact.
func splitArgs(line string) []string {
	line = strings.TrimSpace(line)
	if i := strings.IndexByte(line, '{'); i >= 0 {
		return append(strings.Fields(line[:i]), line[i:])
	}
	return strings.Fields(line)
}

func (p *pilot) dispatch(ctx context.Context, args []string) error {
	switch args[0] {
	case "help":
		usage()
		return nil
	case "doctor":
		return p.doctor(ctx)
	case "observe":
		if len(args) != 3 {
			return errors.New("usage: observe <pid> <window_id>")
		}
		pid, err1 := strconv.ParseInt(args[1], 10, 64)
		win, err2 := strconv.ParseInt(args[2], 10, 64)
		if err1 != nil || err2 != nil {
			return errors.New("pid and window_id must be integers")
		}
		return p.observe(ctx, pid, win)
	case "tools":
		return p.tools(ctx)
	case "windows":
		a := "{}"
		if len(args) > 1 {
			a = fmt.Sprintf(`{"pid":%s}`, args[1])
		}
		return p.call(ctx, "list_windows", a)
	case "call":
		if len(args) < 2 {
			return errors.New("usage: call <tool> [json-args]")
		}
		a := "{}"
		if len(args) > 2 {
			a = strings.Join(args[2:], " ")
		}
		return p.call(ctx, args[1], a)
	default:
		return fmt.Errorf("unknown command %q", args[0])
	}
}

func (p *pilot) doctor(ctx context.Context) error {
	ver, _ := exec.Command(p.driver, "--version").Output()
	fmt.Printf("client driver: %s\nversion:       %s\nsocket:        %s\n", p.driver, strings.TrimSpace(string(ver)), p.socket)
	fmt.Println("(with -socket, permissions and screen below are the DAEMON's machine)")
	fmt.Println("note:          embedded mode — the driver uses the macOS grants of the app that launched the")
	fmt.Println("               daemon (normally your Terminal). Grant it Accessibility + Screen Recording.")
	fmt.Println("\n-- check_permissions (dev path)")
	if err := p.call(ctx, "check_permissions", "{}"); err != nil {
		return err
	}
	fmt.Println("\n-- get_screen_size (dev path)")
	return p.call(ctx, "get_desktop_state", `{"metadata_only":"display"}`)
}

func (p *pilot) tools(ctx context.Context) error {
	s, err := p.devSession(ctx)
	if err != nil {
		return err
	}
	res, err := s.ListTools(ctx, nil)
	if err != nil {
		return err
	}
	for _, t := range res.Tools {
		desc, _, _ := strings.Cut(t.Description, "\n")
		fmt.Printf("%-28s %s\n", t.Name, desc)
	}
	return nil
}

func (p *pilot) call(ctx context.Context, tool, args string) error {
	if !json.Valid([]byte(args)) {
		return errors.New("arguments must be a JSON object")
	}
	s, err := p.devSession(ctx)
	if err != nil {
		return err
	}
	res, err := s.CallTool(ctx, &mcp.CallToolParams{Name: tool, Arguments: json.RawMessage(args)})
	if err != nil {
		return err
	}
	if res.IsError {
		fmt.Println("[tool reported an error]")
	}
	for _, c := range res.Content {
		switch v := c.(type) {
		case *mcp.TextContent:
			fmt.Println(v.Text)
		case *mcp.ImageContent:
			path, err := p.save(fmt.Sprintf("%s-%d.png", tool, p.nextSeq()), v.Data)
			if err != nil {
				return err
			}
			fmt.Printf("[image %s, %d bytes] -> %s\n", v.MIMEType, len(v.Data), path)
		default:
			b, _ := json.Marshal(c)
			fmt.Println(string(b))
		}
	}
	if res.StructuredContent != nil {
		b, _ := json.MarshalIndent(res.StructuredContent, "", "  ")
		fmt.Println(string(b))
	}
	return nil
}

func (p *pilot) nextSeq() int { p.saveSeq++; return p.saveSeq }

func (p *pilot) save(name string, data []byte) (string, error) {
	if err := os.MkdirAll(p.outDir, 0o700); err != nil {
		return "", err
	}
	path := filepath.Join(p.outDir, name)
	return path, os.WriteFile(path, data, 0o600)
}

// observe runs exactly the branch's product path: mcpstdio.NewProcess (the
// owned MCP child with enforced telemetry/update opt-outs) and
// cua.ExecuteWindowObservation (allowlisted get_window_state + bounded decode).
func (p *pilot) observe(ctx context.Context, pid, window int64) error {
	exchange, err := mcpstdio.NewProcess(ctx, mcpstdio.LaunchConfig{
		Executable:  p.driver,
		Socket:      p.socket,
		Environment: append([]string{}, driverEnv...),
	}, mcpstdio.Limits{
		FrameBytes: 48 << 20, SessionBytes: 256 << 20, ResponseBytes: 48 << 20,
		InitTimeout: 15 * time.Second, CallTimeout: 30 * time.Second, CloseTimeout: 5 * time.Second,
	})
	if err != nil {
		return fmt.Errorf("product path: start exchange: %w", err)
	}
	defer exchange.Close()

	req := cua.WindowObservationRequest{
		Target:       cua.WindowTarget{ProcessID: pid, WindowID: window},
		SessionLabel: "cupilot",
		Limits: cua.ObservationLimits{
			ImageMaxDimension: 1600, AXMaxNodes: 2000, AXMaxDepth: 40, AXTimeoutMS: 5000,
		},
		IncludeScreenshot:        true,
		IncludeAccessibilityTree: true,
	}
	start := time.Now()
	res, err := cua.ExecuteWindowObservation(ctx, exchange, req, cua.ResultLimits{
		JSONBytes: 48 << 20, ContentBlocks: 16, ImageBytes: 32 << 20,
		PixelWidth: 8192, PixelHeight: 8192, PixelArea: 8192 * 8192,
	})
	if err != nil {
		return fmt.Errorf("product path: observation: %w", err)
	}
	kind := map[cua.ResultKind]string{cua.ResultPartial: "partial", cua.ResultObservation: "observation", cua.ResultRefused: "refused"}[res.Kind]
	fmt.Printf("result:   %s (%s)\n", kind, time.Since(start).Round(time.Millisecond))
	for _, t := range res.Text {
		fmt.Println("text:    ", t)
	}
	o := res.Observation
	if o == nil {
		return nil
	}
	meta := map[string]any{
		"pid": o.Target.ProcessID, "window_id": o.Target.WindowID,
		"width": o.Width, "height": o.Height, "scale": o.ScreenshotScale,
		"frame_valid": o.ScreenshotFrameValid, "capture_id": o.CaptureID, "snapshot_id": o.SnapshotID,
		"degraded": o.Degraded, "truncated": o.Truncated, "elements_complete": o.ElementsComplete,
		"screenshot_available": o.ScreenshotAvailable, "tree_available": o.TreeAvailable,
	}
	mb, _ := json.MarshalIndent(meta, "", "  ")
	fmt.Println(string(mb))
	if _, err := p.save("observation.json", mb); err != nil {
		return err
	}
	if len(o.PNG) > 0 {
		path, err := p.save("screenshot.png", o.PNG)
		if err != nil {
			return err
		}
		fmt.Println("screenshot ->", path)
		clear(o.PNG)
	}
	if o.TreeMarkdown != "" {
		path, err := p.save("tree.md", []byte(o.TreeMarkdown))
		if err != nil {
			return err
		}
		fmt.Println("tree       ->", path)
	}
	return nil
}
