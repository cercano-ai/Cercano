//go:build darwin || linux

package mcphost

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestPrivateHelper(t *testing.T) {
	mode := ""
	for _, a := range os.Args {
		if strings.HasPrefix(a, "private-helper=") {
			mode = strings.TrimPrefix(a, "private-helper=")
		}
	}
	if mode == "" {
		return
	}
	ready := os.NewFile(4, "ready")
	owner := os.NewFile(5, "owner")
	if os.Getenv("PRIVATE_SENTINEL") != "" || os.Getenv("HTTP_PROXY") != "" {
		os.Exit(91)
	}
	if mode == "eof" {
		fmt.Fprint(os.Stderr, "secret-token")
		os.Exit(0)
	}
	if mode == "bad" {
		fmt.Fprint(ready, "WRONG\n")
		time.Sleep(time.Hour)
		os.Exit(94)
	}
	if mode == "late" {
		io.Copy(io.Discard, owner)
		fmt.Fprint(ready, "READY\n")
		time.Sleep(time.Hour)
		os.Exit(92)
	}
	f := os.NewFile(3, "listener")
	ln, err := net.FileListener(f)
	f.Close()
	if err != nil {
		os.Exit(93)
	}
	server := mcp.NewServer(&mcp.Implementation{Name: "private-helper", Version: "1"}, nil)
	mcp.AddTool(server, &mcp.Tool{Name: "echo"}, func(ctx context.Context, r *mcp.CallToolRequest, in echoIn) (*mcp.CallToolResult, any, error) {
		if in.Text == "wait" {
			<-ctx.Done()
			return nil, nil, ctx.Err()
		}
		if in.Text == "die" {
			os.Exit(0)
		}
		text := in.Text
		if text == "pid" {
			text = strconv.Itoa(os.Getpid())
		}
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: text}}}, nil, nil
	})
	h := mcp.NewStreamableHTTPHandler(func(*http.Request) *mcp.Server { return server }, &mcp.StreamableHTTPOptions{JSONResponse: true})
	handler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, _ := io.ReadAll(r.Body)
		r.Body.Close()
		r.Body = io.NopCloser(bytes.NewReader(b))
		sum := sha256.Sum256(b)
		if r.Host != "private.invalid" || r.Header.Get("Authorization") != "Bearer secret-token" || r.Header.Get(PrivateMetadataHeader) != hex.EncodeToString(sum[:]) {
			http.Error(w, "secret-token", 403)
			return
		}
		h.ServeHTTP(w, r)
	})
	go func() { io.Copy(io.Discard, owner); ln.Close(); os.Exit(0) }()
	fmt.Fprint(ready, "READY\n")
	ready.Close()
	_ = http.Serve(ln, handler)
	os.Exit(0)
}
func privateTestRoot(t *testing.T) string {
	t.Helper()
	base, err := filepath.EvalSymlinks(os.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root, err := os.MkdirTemp(base, "pht-")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { os.RemoveAll(root) })
	return root
}
func privateTestConfig(t *testing.T, root, mode string) OwnedPrivateConfig {
	t.Helper()
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	return OwnedPrivateConfig{Root: root, Executable: exe, Args: []string{"-test.run=^TestPrivateHelper$", "private-helper=" + mode}, Resolver: func(ctx context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		sum := sha256.Sum256(a.Body)
		return PrivateAdmission{Token: "secret-token", Headers: http.Header{PrivateMetadataHeader: []string{hex.EncodeToString(sum[:])}}}, nil
	}}
}
func assertPrivateClean(t *testing.T, root string) {
	t.Helper()
	entries, err := os.ReadDir(root)
	if err != nil {
		t.Fatal(err)
	}
	for _, e := range entries {
		if e.Name() != "transport.lock" {
			t.Errorf("retained generation: %s", e.Name())
		}
	}
}
func TestPrivateSDKLifecycle(t *testing.T) {
	t.Setenv("PRIVATE_SENTINEL", "must-not-inherit")
	t.Setenv("HTTP_PROXY", "http://invalid.invalid")
	root := privateTestRoot(t)
	cfg := privateTestConfig(t, root, "normal")
	resolver := cfg.Resolver
	var mu sync.Mutex
	attempts := map[string]bool{}
	generation := ""
	cfg.Resolver = func(ctx context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		mu.Lock()
		defer mu.Unlock()
		if a.Endpoint != privateEndpoint || a.Target != "/mcp" || a.AttemptID == "" || attempts[a.AttemptID] || a.Generation == "" {
			t.Error("invalid attempt")
		}
		if generation != "" && generation != a.Generation {
			t.Error("generation changed")
		}
		generation = a.Generation
		attempts[a.AttemptID] = true
		admission, err := resolver(ctx, a)
		// Snapshot changes must not change the exact bytes sent to the child.
		clear(a.Body)
		a.Headers.Set("Mcp-Protocol-Version", "wrong")
		return admission, err
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	p, err := StartOwnedPrivateHTTP(ctx, cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer p.Close()
	c, err := dial(ctx, p.Transport())
	if err != nil {
		t.Fatal(err)
	}
	c.http = true
	tools, err := c.listTools(ctx)
	if err != nil || len(tools) != 1 {
		t.Fatalf("discovery: %v", err)
	}
	text, _, _, err := c.call(ctx, "echo", []byte(`{"text":"secret-token"}`))
	if err != nil || text != "[redacted]" {
		t.Fatalf("reflection: %q %v", text, err)
	}
	text, _, _, err = c.call(ctx, "echo", []byte(`{"text":"pid"}`))
	if err != nil {
		t.Fatal(err)
	}
	pid, err := strconv.Atoi(text)
	if err != nil {
		t.Fatal(err)
	}
	callCtx, stop := context.WithTimeout(ctx, 50*time.Millisecond)
	_, _, _, err = c.call(callCtx, "echo", []byte(`{"text":"wait"}`))
	stop()
	if err == nil {
		t.Fatal("call not canceled")
	}
	if err = c.close(); err != nil {
		t.Fatal(err)
	}
	p.Close()
	if err = syscall.Kill(pid, 0); err != syscall.ESRCH {
		t.Fatalf("child not reaped: %v", err)
	}
	if _, err = p.client.Post(privateEndpoint, "application/json", strings.NewReader(`{}`)); err == nil {
		t.Fatal("closed generation accepted request")
	}
	assertPrivateClean(t, root)
}
func TestPrivateStartupFailures(t *testing.T) {
	for _, mode := range []string{"eof", "late", "bad", "missing"} {
		t.Run(mode, func(t *testing.T) {
			root := privateTestRoot(t)
			ctx, cancel := context.WithTimeout(context.Background(), 100*time.Millisecond)
			defer cancel()
			cfg := privateTestConfig(t, root, mode)
			if mode == "missing" {
				cfg.Executable = filepath.Join(root, "missing-executable")
			}
			p, err := StartOwnedPrivateHTTP(ctx, cfg)
			if p != nil || err != errHTTP {
				t.Fatalf("startup published: %v", err)
			}
			assertPrivateClean(t, root)
		})
	}
}
func TestPrivateChildDeath(t *testing.T) {
	root := privateTestRoot(t)
	p, err := StartOwnedPrivateHTTP(context.Background(), privateTestConfig(t, root, "normal"))
	if err != nil {
		t.Fatal(err)
	}
	defer p.Close()
	c, err := dial(context.Background(), p.Transport())
	if err != nil {
		t.Fatal(err)
	}
	c.http = true
	_, _, _, err = c.call(context.Background(), "echo", []byte(`{"text":"die"}`))
	if err == nil {
		t.Fatal("death succeeded")
	}
	select {
	case <-p.done:
	case <-time.After(3 * time.Second):
		t.Fatal("child not reaped")
	}
	assertPrivateClean(t, root)
}
func TestPrivateAuthorityRejected(t *testing.T) {
	root := privateTestRoot(t)
	unsafe := filepath.Join(root, "unsafe")
	os.Mkdir(unsafe, 0700)
	os.Chmod(unsafe, 0777)
	cfg := privateTestConfig(t, filepath.Join(unsafe, "leaf"), "normal")
	if p, err := StartOwnedPrivateHTTP(context.Background(), cfg); p != nil || err != errHTTP {
		t.Fatal("unsafe parent accepted")
	}
	link := filepath.Join(root, "link")
	os.Symlink(root, link)
	cfg.Root = filepath.Join(link, "leaf")
	if p, err := StartOwnedPrivateHTTP(context.Background(), cfg); p != nil || err != errHTTP {
		t.Fatal("symlink accepted")
	}
}
