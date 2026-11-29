//go:build darwin || linux

package mcphost

import (
	"context"
	"io"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"time"

	"cercano/source/server/internal/filelock"
)

// StartOwnedPrivateHTTP starts only a trusted local child, never a configured
// remote endpoint. This is a current-UID/root trust boundary, not a sandbox.
// Unsupported platforms fail closed; path-length limits also fail closed.
func StartOwnedPrivateHTTP(parent context.Context, cfg OwnedPrivateConfig) (_ *OwnedPrivateHTTP, result error) {
	if parent.Err() != nil || cfg.Resolver == nil || !filepath.IsAbs(cfg.Executable) {
		return nil, errHTTP
	}
	authority, err := filelock.NewPrivateAuthority(cfg.Root)
	if err != nil {
		return nil, errHTTP
	}
	// Revalidate ancestor and leaf identity before using the namespace. All
	// writable ancestors are trusted (sticky parents are validated by filelock).
	unlock, ok, err := authority.TryLock("transport.lock")
	if err != nil || !ok {
		return nil, errHTTP
	}
	defer unlock()
	dir, err := os.MkdirTemp(cfg.Root, "p-")
	if err != nil {
		return nil, errHTTP
	}
	identity, err := os.Lstat(dir)
	if err != nil {
		_ = os.Remove(dir)
		return nil, errHTTP
	}
	path := filepath.Join(dir, "s")
	var socketIdentity os.FileInfo
	var generationAuthority *filelock.PrivateAuthority
	validate := func() bool {
		if authority.Validate() != nil {
			return false
		}
		info, e := os.Lstat(dir)
		if e != nil || !os.SameFile(identity, info) {
			return false
		}
		if generationAuthority != nil && generationAuthority.Validate() != nil {
			return false
		}
		if socketIdentity != nil {
			s, e := os.Lstat(path)
			if e != nil || !os.SameFile(socketIdentity, s) || s.Mode()&os.ModeSocket == 0 || s.Mode().Perm() != 0600 {
				return false
			}
		}
		return true
	}
	cleanup := func() {
		// Retain all paths on mismatch rather than touching replacement authority.
		// Validation and pathname unlink/dial are not atomic against UID/root races.
		if !validate() {
			return
		}
		if socketIdentity != nil {
			_ = os.Remove(path)
		}
		_ = os.Remove(dir) // unexpected child entries are deliberately retained
	}
	handedOff := false
	defer func() {
		if !handedOff {
			cleanup()
		}
	}()
	if generationAuthority, err = filelock.NewPrivateAuthority(dir); err != nil {
		return nil, errHTTP
	}
	listener, err := net.ListenUnix("unix", &net.UnixAddr{Name: path, Net: "unix"})
	if err != nil {
		return nil, errHTTP
	}
	listener.SetUnlinkOnClose(false)
	defer listener.Close()
	if os.Chmod(path, 0600) != nil {
		return nil, errHTTP
	}
	socketIdentity, err = os.Lstat(path)
	if err != nil || !validate() {
		return nil, errHTTP
	}
	fd, err := listener.File()
	if err != nil {
		return nil, errHTTP
	}
	defer fd.Close()
	readyR, readyW, err := os.Pipe()
	if err != nil {
		return nil, errHTTP
	}
	defer readyR.Close()
	defer readyW.Close()
	ownerR, ownerW, err := os.Pipe()
	if err != nil {
		return nil, errHTTP
	}
	defer ownerR.Close()
	defer func() {
		if !handedOff {
			ownerW.Close()
		}
	}()
	null, err := os.OpenFile(os.DevNull, os.O_WRONLY, 0)
	if err != nil {
		return nil, errHTTP
	}
	defer null.Close()
	generation, err := privateGeneration()
	if err != nil {
		return nil, errHTTP
	}
	ctx, cancel := context.WithCancel(parent)
	defer func() {
		if !handedOff {
			cancel()
		}
	}()
	cmd := exec.Command(cfg.Executable, append([]string(nil), cfg.Args...)...)
	cmd.Dir = dir
	// Explicit from-scratch environment. No ambient PATH, proxy, auth, Python
	// import settings or account variables. Secrets belong only in the resolver.
	cmd.Env = []string{"HOME=" + dir, "TMPDIR=" + dir, "XDG_CONFIG_HOME=" + dir, "XDG_CACHE_HOME=" + dir, "PYTHONDONTWRITEBYTECODE=1", "OTEL_SDK_DISABLED=true", "DO_NOT_TRACK=1"}
	cmd.ExtraFiles = []*os.File{fd, readyW, ownerR}
	// /dev/null has constant memory use and cannot reflect raw logs or block Wait
	// on descendant-held output pipes. Never expose exec errors or child output.
	cmd.Stdout = null
	cmd.Stderr = null
	if ctx.Err() != nil || !validate() || cmd.Start() != nil {
		return nil, errHTTP
	}
	fd.Close()
	listener.Close()
	readyW.Close()
	ownerR.Close()
	exited := make(chan struct{})
	go func() { _ = cmd.Wait(); cancel(); close(exited) }()
	network := &http.Transport{Proxy: nil, DisableKeepAlives: true, DisableCompression: true, ForceAttemptHTTP2: false, MaxConnsPerHost: 4, ResponseHeaderTimeout: 30 * time.Second, MaxResponseHeaderBytes: 16 << 10,
		DialContext: func(c context.Context, n, a string) (net.Conn, error) {
			if n != "tcp" || a != "private.invalid:80" || ctx.Err() != nil || !validate() {
				cancel()
				return nil, errHTTP
			}
			return (&net.Dialer{Timeout: 5 * time.Second}).DialContext(c, "unix", path)
		}}
	p := &OwnedPrivateHTTP{cancel: cancel, done: make(chan struct{})}
	p.client = &http.Client{Transport: newPrivateTransport(ctx, generation, func(c context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		if ctx.Err() != nil || !validate() {
			cancel()
			return PrivateAdmission{}, errHTTP
		}
		return cfg.Resolver(c, a)
	}, network), Timeout: 2 * time.Minute, CheckRedirect: func(*http.Request, []*http.Request) error { return errHTTP }}
	go func() {
		<-ctx.Done()
		ownerW.Close()
		readyR.Close()
		network.CloseIdleConnections()
		// Brief cooperative EOF shutdown, then mandatory kill and reap. Wait is
		// owned exactly once above; no restart or recovery loop exists.
		timer := time.NewTimer(250 * time.Millisecond)
		select {
		case <-exited:
		case <-timer.C:
			_ = cmd.Process.Kill()
			<-exited
		}
		timer.Stop()
		cleanup()
		close(p.done)
	}()
	handedOff = true
	ready := make(chan bool, 1)
	go func() {
		var b [6]byte
		_, e := io.ReadFull(readyR, b[:])
		ready <- e == nil && string(b[:]) == "READY\n"
	}()
	timer := time.NewTimer(15 * time.Second)
	defer timer.Stop()
	select {
	case valid := <-ready:
		if !valid || ctx.Err() != nil {
			p.Close()
			return nil, errHTTP
		}
	case <-ctx.Done():
		p.Close()
		return nil, errHTTP
	case <-timer.C:
		p.Close()
		return nil, errHTTP
	}
	// Cancellation/exit or namespace replacement is terminal, including at READY.
	if ctx.Err() != nil || !validate() {
		p.Close()
		return nil, errHTTP
	}
	return p, nil
}
