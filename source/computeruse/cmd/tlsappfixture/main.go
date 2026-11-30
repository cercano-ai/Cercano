// tlsappfixture is synthetic test infrastructure, never a production listener.
package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math/big"
	"net"
	"os"
	"strconv"
	"sync/atomic"
	"syscall"
	"time"

	"cercano/source/computeruse/localauth"
)

func identity() (localauth.HandshakeConfig, []byte, error) {
	k, e := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if e != nil {
		return localauth.HandshakeConfig{}, nil, e
	}
	spki, e := x509.MarshalPKIXPublicKey(k.Public())
	if e != nil {
		return localauth.HandshakeConfig{}, nil, e
	}
	p, e := localauth.NewTrustedSPKI(spki)
	if e != nil {
		return localauth.HandshakeConfig{}, nil, e
	}
	now := time.Now()
	c := &x509.Certificate{SerialNumber: big.NewInt(1), Subject: pkix.Name{CommonName: "synthetic"}, NotBefore: now.Add(-time.Minute), NotAfter: now.Add(time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}, SignatureAlgorithm: x509.ECDSAWithSHA256}
	der, e := x509.CreateCertificate(rand.Reader, c, c, k.Public(), k)
	cfg := localauth.HandshakeConfig{Certificate: der, Signer: k, LocalPin: p, Clock: time.Now, Timeout: 8 * time.Second}
	if e == nil {
		e = localauth.ValidateCertificate(der, p, localauth.Server, now)
	}
	return cfg, spki, e
}

type result struct {
	Bytes             int64
	Enrollments       int32
	Accepted          bool
	DidResume         bool
	Preface           bool
	HandshakeComplete bool
	ReadAttempted     bool
	Observation       string
	PeerOpen          bool
	Terminal          string
}

type deadlineReader interface {
	io.Reader
	SetReadDeadline(time.Time) error
}

// Only a completed, real bounded read can produce a held observation. Temporary
// TLS read timeouts are resumable in pinned Go 1.26.3; write/handshake timeouts
// are NOT used for this barrier. Never proceed if deadline setup/reset failed.
func observe(c deadlineReader, r *result, b []byte) (int, error) {
	if err := c.SetReadDeadline(time.Now().Add(250 * time.Millisecond)); err != nil {
		r.Observation = "deadline-failed"
		return 0, err
	}
	r.ReadAttempted = true
	n, err := c.Read(b)
	r.Bytes += int64(n)
	r.Observation = "read-completed"
	var ne net.Error
	resumable := errors.As(err, &ne) && ne.Timeout() && ne.Temporary()
	if resumable {
		r.Observation = "bounded-read-timeout"
	}
	if e := c.SetReadDeadline(time.Now().Add(8 * time.Second)); e != nil {
		r.Observation = "deadline-failed"
		return n, e
	}
	if resumable {
		return n, nil
	}
	return n, err
}

func terminal(err error) string {
	if errors.Is(err, io.EOF) {
		return "eof"
	}
	var op *net.OpError
	// Pinned crypto/tls uses this Op only for received TLS alerts. No raw
	// socket Read is passed here, and no peer diagnostic is emitted.
	if errors.As(err, &op) && op.Op == "remote error" {
		return "alert"
	}
	var ne net.Error
	if errors.As(err, &ne) && ne.Timeout() {
		return "timeout"
	}
	return "read-failed"
}

func awaitObservation(ch <-chan result, timeout time.Duration) result {
	select {
	case r := <-ch:
		return r
	case <-time.After(timeout):
		return result{Observation: "unobserved"}
	}
}

// A separate clock forces peer cleanup even when the controller's drain stalls.
// Only the literal release command succeeds; timeout/EOF/invalid control fail.
func closeBarrier(c io.Closer, abort io.Closer, commands <-chan string, deadline <-chan time.Time) (err error) {
	defer func() {
		if err != nil {
			// Failure cleanup must not wait for a TLS close-notify write.
			abort.Close()
		} else {
			err = c.Close()
		}
	}()
	select {
	case command, ok := <-commands:
		if !ok || command != "release-close" {
			return fmt.Errorf("close command")
		}
		select {
		case <-deadline:
			return fmt.Errorf("close timeout")
		default:
		}
		return nil
	case <-deadline:
		return fmt.Errorf("close timeout")
	}
}

func main() {
	if run() != nil {
		fmt.Fprintln(os.Stderr, "TLS fixture failed")
		os.Exit(1)
	}
}
func run() error {
	// Keep the inherited witness descriptor open until process exit. The parent
	// requires this Go marker plus EOF, not merely the .NET leader's exit.
	fd, err := strconv.Atoi(os.Getenv("TLS_FIXTURE_WITNESS_FD"))
	if err != nil || fd < 3 {
		return fmt.Errorf("witness")
	}
	if n, err := syscall.Write(fd, []byte{'G'}); err != nil || n != 1 {
		return fmt.Errorf("witness")
	}
	if len(os.Args) != 3 || os.Args[1] != "--fixture" {
		return fmt.Errorf("arguments")
	}
	cfg, pin, e := identity()
	if e != nil {
		return e
	}
	l, e := net.Listen("unix", os.Args[2])
	if e != nil {
		return e
	}
	defer l.Close()
	defer os.Remove(os.Args[2])
	if e = os.Chmod(os.Args[2], 0600); e != nil {
		return e
	}
	// Process lifetime is bounded even if the harness disappears or a command stalls.
	timer := time.AfterFunc(60*time.Second, func() { os.Exit(2) })
	defer timer.Stop()
	out := json.NewEncoder(os.Stdout)
	if e = out.Encode(map[string]string{"Pin": base64.StdEncoding.EncodeToString(pin)}); e != nil {
		return e
	}
	scan := bufio.NewScanner(os.Stdin)
	scan.Buffer(make([]byte, 1024), 4096)
	if !scan.Scan() {
		return io.EOF
	}
	enrolled, e := base64.StdEncoding.DecodeString(scan.Text())
	if e != nil {
		return e
	}
	trusted, e := localauth.NewTrustedSPKI(enrolled)
	if e != nil {
		return e
	}
	for attempt := 0; attempt < 5; attempt++ {
		if !scan.Scan() || (scan.Text() != "start" && scan.Text() != "start-close-barrier") {
			return fmt.Errorf("command")
		}
		barrier := scan.Text() == "start-close-barrier"
		var calls atomic.Int32
		observed := make(chan result, 1)
		proceed := make(chan struct{})
		done := make(chan result, 1)
		ready := make(chan result, 1)
		commands := make(chan string, 1)
		go func() {
			r := result{Observation: "handshake-failed"}
			reported := false
			defer func() {
				r.Enrollments = calls.Load()
				if !reported {
					observed <- r
				}
				done <- r
			}()
			raw, err := l.Accept()
			if err != nil {
				return
			}
			conn, err := localauth.ServerHandshake(context.Background(), raw, cfg, func(ctx context.Context, candidate []byte) (localauth.TrustedSPKI, error) {
				calls.Add(1)
				if !bytes.Equal(candidate, enrolled) {
					return localauth.TrustedSPKI{}, localauth.ErrTrust
				}
				return trusted, nil
			})
			if err != nil {
				return
			}
			defer conn.Close()
			r.Accepted = true
			r.HandshakeComplete = true
			r.DidResume = conn.ConnectionState().DidResume
			b := make([]byte, 24)
			total, err := observe(conn, &r, b)
			observed <- r
			reported = true
			// No second read until controller has inspected the held result.
			select {
			case <-proceed:
			case <-time.After(10 * time.Second):
				return
			}
			for err == nil && total < len(b) {
				var n int
				n, err = conn.Read(b[total:])
				r.Bytes += int64(n)
				total += n
			}
			if err != nil {
				r.Terminal = terminal(err)
			}
			r.Preface = total == 24 && string(b) == "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"
			if barrier && r.Preface {
				r.Enrollments = calls.Load()
				r.PeerOpen = true
				ready <- r
				if closeBarrier(conn, raw, commands, time.After(6*time.Second)) != nil {
					r.Terminal = "close-barrier-failed"
				}
				r.PeerOpen = false
			}
		}()
		if !scan.Scan() || scan.Text() != "probe" {
			return fmt.Errorf("command")
		}
		observation := awaitObservation(observed, 2*time.Second)
		if e = out.Encode(observation); e != nil {
			return e
		}

		if !scan.Scan() || scan.Text() != "finish" {
			return fmt.Errorf("command")
		}
		close(proceed)
		if barrier {
			select {
			case r := <-ready:
				if e = out.Encode(r); e != nil {
					return e
				}
				if !scan.Scan() {
					close(commands)
				} else {
					commands <- scan.Text()
				}
			case <-done:
				return fmt.Errorf("preface barrier not reached")
			case <-time.After(10 * time.Second):
				return fmt.Errorf("preface timeout")
			}
		}
		select {
		case r := <-done:
			if barrier && r.Terminal == "close-barrier-failed" {
				return fmt.Errorf("close barrier")
			}
			if e = out.Encode(r); e != nil {
				return e
			}
		case <-time.After(10 * time.Second):
			return fmt.Errorf("timeout")
		}
	}
	return nil
}
