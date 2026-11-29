//go:build darwin || linux

// Durable local-only exact inherited-descriptor helper (stdlib). No production packages, Google, TCP, or credentials.
package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"syscall"
	"time"
)

func must(err error) {
	if err != nil {
		panic(err)
	}
}
func check(ok bool, msg string) {
	if !ok {
		panic(msg)
	}
}
func hash(b []byte) string { s := sha256.Sum256(b); return hex.EncodeToString(s[:]) }

var children []*child

// Capture synthetic test markers without racing exec's output-copy goroutine.
type capture struct {
	mu       sync.Mutex
	buf      bytes.Buffer
	started  chan struct{}
	signaled bool
}

func (c *capture) Write(p []byte) (int, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	n, err := c.buf.Write(p)
	if !c.signaled && bytes.Contains(c.buf.Bytes(), []byte("LIFESPAN_STARTING")) {
		c.signaled = true
		close(c.started)
	}
	return n, err
}
func (c *capture) String() string {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.buf.String()
}

type child struct {
	waited    bool
	cleaned   bool
	cmd       *exec.Cmd
	control   *os.File
	ready     chan string
	done      chan error
	path, dir string
	log       capture
}

func start(mode string) *child {
	dir, err := os.MkdirTemp(".", "run-")
	must(err)
	must(os.Chmod(dir, 0700))
	path := filepath.Join(dir, "m.sock") // relative: avoid Darwin's short sockaddr_un path limit
	ln, err := net.ListenUnix("unix", &net.UnixAddr{Name: path, Net: "unix"})
	must(err)
	ln.SetUnlinkOnClose(false)
	must(os.Chmod(path, 0600))
	for _, p := range []string{dir, path} {
		st, e := os.Lstat(p)
		must(e)
		check(st.Sys().(*syscall.Stat_t).Uid == uint32(os.Getuid()), "wrong owner")
		if p == dir {
			check(st.Mode().Perm() == 0700, "directory mode")
		} else {
			check(st.Mode()&os.ModeSocket != 0 && st.Mode().Perm() == 0600, "socket mode")
		}
	}
	fd, err := ln.File()
	must(err)
	readyR, readyW, err := os.Pipe()
	must(err)
	ctlR, ctlW, err := os.Pipe()
	must(err)
	c := &child{dir: dir, path: path, control: ctlW, ready: make(chan string, 1), done: make(chan error, 1)}
	py, err := filepath.Abs("../../scratch/google-upstream-runtime/venv/bin/python")
	must(err)
	args := []string{"-I", "-B", "fixture.py"}
	if mode == "slow" || strings.HasPrefix(mode, "fail-") || mode == "cancel-factory" {
		args = append(args, mode)
	}
	c.cmd = exec.Command(py, args...)
	home, err := filepath.Abs(".")
	must(err)
	// Empty ambient environment: no credential, proxy, account, or metadata inheritance.
	c.cmd.Env = []string{"HOME=" + home, "XDG_CONFIG_HOME=" + home, "XDG_CACHE_HOME=" + home, "TMPDIR=" + home, "PYTHONDONTWRITEBYTECODE=1", "OTEL_SDK_DISABLED=true", "DO_NOT_TRACK=1"}
	c.cmd.ExtraFiles = []*os.File{fd, readyW, ctlR} // child descriptors 3,4,5 only
	if mode == "invalid" {
		c.cmd.ExtraFiles[0] = ctlR
	}
	if mode == "bad-ready" {
		c.cmd.ExtraFiles[1] = readyR
	}
	if mode == "bad-owner" {
		c.cmd.ExtraFiles[2] = ctlW
	}
	if mode == "nonlistening" {
		raw, e := syscall.Socket(syscall.AF_UNIX, syscall.SOCK_STREAM, 0)
		must(e)
		nonlistener := os.NewFile(uintptr(raw), "nonlistener")
		defer nonlistener.Close()
		must(syscall.Bind(raw, &syscall.SockaddrUnix{Name: filepath.Join(dir, "b.sock")}))
		c.cmd.ExtraFiles[0] = nonlistener
	}
	c.log.started = make(chan struct{})
	c.cmd.Stdout = &c.log
	c.cmd.Stderr = &c.log
	must(c.cmd.Start())
	children = append(children, c)
	// Parent retains no listener or child-side control/readiness handles.
	must(fd.Close())
	must(ln.Close())
	must(readyW.Close())
	must(ctlR.Close())
	go func() {
		defer readyR.Close()
		s, _ := bufio.NewReader(io.LimitReader(readyR, 16)).ReadString('\n')
		c.ready <- s
	}()
	go func() { c.done <- c.cmd.Wait() }()
	return c
}
func (c *child) wait(expectOK bool) {
	select {
	case err := <-c.done:
		c.waited = true
		check((err == nil) == expectOK, "unexpected child exit: "+fmt.Sprint(err)+" "+c.log.String())
	case <-time.After(8 * time.Second):
		c.cmd.Process.Kill()
		<-c.done
		c.waited = true
		panic("child shutdown timeout")
	}
}
func (c *child) cleanup() {
	if c.cleaned {
		return
	}
	c.cleaned = true
	c.control.Close()
	if !c.waited {
		select {
		case <-c.done:
		case <-time.After(2 * time.Second):
			c.cmd.Process.Kill()
			<-c.done
		}
		c.waited = true
	}
	must(os.RemoveAll(c.dir))
	_, err := os.Lstat(c.dir)
	check(os.IsNotExist(err), "cleanup failed")
}
func (c *child) transport() *http.Transport {
	return &http.Transport{Proxy: nil, DialContext: func(ctx context.Context, network, addr string) (net.Conn, error) {
		if network != "tcp" || addr != "private.invalid:80" {
			return nil, fmt.Errorf("endpoint rejected")
		}
		return (&net.Dialer{Timeout: time.Second}).DialContext(ctx, "unix", c.path)
	}, DisableCompression: true, MaxConnsPerHost: 2, MaxIdleConnsPerHost: 1, ResponseHeaderTimeout: 2 * time.Second, MaxResponseHeaderBytes: 16384}
}
func main() {
	defer func() {
		for _, c := range children {
			c.cleanup()
		}
	}()
	check(runtime.GOOS == "darwin" || runtime.GOOS == "linux", "unsupported platform closed")
	c := start("normal")
	defer c.cleanup()
	select {
	case s := <-c.ready:
		if s != "READY\n" {
			c.wait(true)
			panic("bad startup")
		}
	case <-time.After(12 * time.Second):
		panic("readiness timeout")
	}
	fmt.Println("PASS prebound AF_UNIX; uid-owned 0700 dir/0600 socket; inherited fd; lifespan+accept readiness")
	tr := c.transport()
	defer tr.CloseIdleConnections()
	client := &http.Client{Transport: tr, Timeout: 3 * time.Second, CheckRedirect: func(_ *http.Request, _ []*http.Request) error { return fmt.Errorf("redirect denied") }}
	secret := make([]byte, 32)
	_, err := rand.Read(secret)
	must(err)
	token := hex.EncodeToString(secret) // memory-only synthetic bearer
	session := ""
	protocol := "2025-11-25"
	sequence := 0
	tokens := []string{}
	request := func(method, body, mutation string) (int, http.Header, []byte) {
		sequence++
		_, er := rand.Read(secret)
		must(er)
		token = hex.EncodeToString(secret)
		tokens = append(tokens, token)
		issued := time.Now().Unix() - int64(sequence)
		extraScope := fmt.Sprintf("synthetic.extra.%d", sequence)
		nonce := make([]byte, 24)
		_, er = rand.Read(nonce)
		must(er)
		if strings.Contains(body, "tools/call") {
			body = fmt.Sprintf(`{"jsonrpc":"2.0","id":%d,"method":"tools/call","params":{"name":"inspect_private_request","arguments":{"value":"synthetic-only","expected_hash":"%s","expected_scope":"%s","expected_issued":%d,"nonce":"%s"}}}`, sequence, hash([]byte(token)), extraScope, issued, hex.EncodeToString(nonce))
		}
		if mutation == "tool-error" {
			body = strings.Replace(body, "synthetic-only", "raise", 1)
		}
		req, e := http.NewRequest(method, "http://private.invalid/mcp", strings.NewReader(body))
		must(e)
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("Accept", "application/json, text/event-stream")
		req.Header.Set("MCP-Protocol-Version", protocol)
		if session != "" {
			req.Header.Set("Mcp-Session-Id", session)
		}
		req.Header.Set("Authorization", "Bearer "+token)

		var sessionValue any
		if session != "" {
			sessionValue = session
		}
		now := time.Now().Unix()
		m := map[string]any{
			"version": 1, "bearer_sha256": hash([]byte(token)), "body_sha256": hash([]byte(body)),
			"endpoint": "http://private.invalid/mcp", "method": method, "target": "/mcp", "session": sessionValue,
			"protocol_headers": map[string]any{"mcp-protocol-version": protocol, "content-type": "application/json", "accept": "application/json, text/event-stream"},
			"nonce":            hex.EncodeToString(nonce), "generation": strings.Repeat("g", 24),
			"credential_revision": strings.Repeat("r", 24), "connection": strings.Repeat("c", 24),
			"client_id": "synthetic-client", "subject": "synthetic-subject", "email": "synthetic@example.invalid",
			"granted_scopes": []string{"synthetic.scope", extraScope}, "issued_at": issued, "accept_until": issued + 30, "token_expires_at": now + 300,
		}
		if mutation == "body" {
			m["body_sha256"] = hash([]byte("tampered"))
		}
		if mutation == "scopes" {
			m["granted_scopes"] = []string{"wrong.scope"}
		}
		if mutation == "expired" {
			m["accept_until"] = now - 1
		}
		if mutation == "schema" {
			m["version"] = true
		}
		b, e := json.Marshal(m)
		must(e)
		v := base64.StdEncoding.EncodeToString(b)
		if mutation != "missing" {
			req.Header.Set("X-Cercano-Private-Metadata", v)
		}
		if mutation == "duplicate" {
			req.Header.Add("X-Cercano-Private-Metadata", v)
		}
		res, e := client.Do(req)
		must(e)
		defer res.Body.Close()
		out, e := io.ReadAll(io.LimitReader(res.Body, 65537))
		must(e)
		check(len(out) <= 65536, "response too big")
		return res.StatusCode, res.Header, out
	}
	init := `{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"scratch-go","version":"0"}}}`
	for _, mutation := range []string{"missing", "body", "duplicate", "scopes", "expired", "schema"} {
		s, _, rejected := request("POST", init, mutation)
		check(string(rejected) == "private request rejected", "non-generic rejection")
		check(s == 403, "invalid header accepted")
	}
	fmt.Println("PASS missing/duplicate/body/scopes/expired/schema rejected before MCP")
	s, h, b := request("POST", init, "")
	check(s == 200, "initialize failed: "+string(b))
	session = h.Get("Mcp-Session-Id")
	check(session != "", "missing stateful session")
	var initResult struct {
		Result struct {
			ProtocolVersion string `json:"protocolVersion"`
		} `json:"result"`
	}
	must(json.Unmarshal(b, &initResult))
	check(initResult.Result.ProtocolVersion == protocol, "protocol negotiation")
	s, _, b = request("POST", `{"jsonrpc":"2.0","method":"notifications/initialized"}`, "")
	check(s == 202, "notification failed: "+string(b))
	s, _, b = request("POST", `{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}`, "")
	check(s == 200 && bytes.Contains(b, []byte("inspect_private_request")), "tools/list failed: "+string(b))
	s, _, b = request("POST", `{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"inspect_private_request","arguments":{"value":"synthetic-only"}}}`, "")
	check(s == 200 && bytes.Contains(b, []byte(`"exact_metadata":true`)) && bytes.Contains(b, []byte("synthetic-only")), "tool call failed: "+string(b))
	for i := 0; i < 2; i++ {
		s, _, b = request("POST", `{"method":"tools/call"}`, "")
		check(s == 200 && bytes.Contains(b, []byte(`"exact_metadata":true`)), "fresh tool context failed")
	}
	fmt.Println("PASS three tools see distinct current token/scope/issued/nonce; all prior shared requests revoked")
	s, _, b = request("POST", `{"method":"tools/call"}`, "tool-error")
	check(s == 200 && bytes.Contains(b, []byte(`"isError":true`)) && !bytes.Contains(b, []byte("RAW_SYNTHETIC_ERROR")), "tool error not masked")
	for _, t := range tokens {
		check(!bytes.Contains(b, []byte(t)), "response token leak")
	}
	fmt.Println("PASS generic admission rejection and masked token-bearing tool exception")
	s, _, b = request("DELETE", "", "")
	check(s == 200, "DELETE failed: "+string(b))
	s, _, _ = request("POST", `{"jsonrpc":"2.0","id":4,"method":"tools/list"}`, "")
	check(s == 404, "closed session accepted")
	fmt.Println("PASS real FastMCP HTTP initialize/initialized/list/call/DELETE; exact private request metadata reaches tool; deleted session=404")
	tr.CloseIdleConnections()
	must(c.control.Close())
	c.wait(true)
	check(strings.Contains(c.log.String(), "LIFESPAN_STOPPED") && strings.Contains(c.log.String(), "CHILD_OK guard_blocks=0"), "child guard/import proof failed: "+c.log.String())
	_, e := net.DialTimeout("unix", c.path, 200*time.Millisecond)
	check(e != nil, "listener survived owner EOF")
	for _, t := range tokens {
		check(!strings.Contains(c.log.String(), t), "token logged")
	}
	check(!strings.Contains(c.log.String(), "RAW_SYNTHETIC_ERROR") && !strings.Contains(c.log.String(), "Traceback"), "raw request error logged")
	fmt.Print(strings.TrimSpace(c.log.String()) + "\n")
	fmt.Println("PASS owner-control EOF shuts child/listener; no synthetic bearer in child output")
	// Child death must invalidate new HTTP requests, not silently reconnect elsewhere.
	d := start("normal")
	select {
	case r := <-d.ready:
		check(r == "READY\n", "second startup")
	case <-time.After(12 * time.Second):
		panic("second timeout")
	}
	must(d.cmd.Process.Kill())
	d.wait(false)
	_, e = net.DialTimeout("unix", d.path, 200*time.Millisecond)
	check(e != nil, "dead child listener survived")
	d.cleanup()
	fmt.Println("PASS child death: no remaining listener")
	// Observable owner EOF during delayed startup suppresses readiness.
	slow := start("slow")
	select {
	case <-slow.log.started:
	case <-time.After(12 * time.Second):
		panic("delayed lifespan marker timeout")
	}
	must(slow.control.Close())
	slow.wait(true)
	check(<-slow.ready == "", "cancelled startup published readiness")
	check(strings.Contains(slow.log.String(), "LIFESPAN_STOPPED"), "startup cancel failed")
	slow.cleanup()
	fmt.Println("PASS owner EOF during delayed startup: no readiness publication")
	for _, sendData := range []bool{false, true} {
		early := start("normal")
		if sendData {
			_, err := early.control.Write([]byte("unexpected"))
			must(err)
		} else {
			must(early.control.Close())
		}
		early.wait(true)
		check(<-early.ready == "", "terminal early control published readiness")
		early.cleanup()
	}
	fmt.Println("PASS owner EOF/control data before startup: no readiness")
	for _, mode := range []string{"invalid", "nonlistening", "bad-ready", "bad-owner", "fail-lifespan", "fail-factory", "cancel-factory"} {
		bad := start(mode)
		bad.wait(false)
		check(<-bad.ready == "", "failed startup published readiness")
		check(bad.log.String() == "private launcher failed\n", "failure output was not fixed generic error")
		check(!strings.Contains(bad.log.String(), "Traceback") && !strings.Contains(bad.log.String(), "synthetic-secret") && !strings.Contains(bad.log.String(), "RAW_SYNTHETIC_ERROR"), "raw bootstrap error leaked")
		bad.cleanup()
	}
	fmt.Println("PASS invalid/non-listening listener, bad control descriptors, failed lifespan: no readiness")
	shutdown := start("fail-shutdown")
	select {
	case r := <-shutdown.ready:
		check(r == "READY\n", "shutdown-failure fixture startup")
	case <-time.After(12 * time.Second):
		panic("shutdown-failure readiness timeout")
	}
	must(shutdown.control.Close())
	shutdown.wait(false)
	check(shutdown.log.String() == "private launcher failed\n", "shutdown failure not generic")
	shutdown.cleanup()
	fmt.Println("PASS factory/cancellation/startup/shutdown failures: nonzero, fixed generic error; failed startup has no READY")
	fmt.Println("ALL LOCAL-ONLY PROBES PASSED (no upstream imports, no Google, no TCP)")
}
