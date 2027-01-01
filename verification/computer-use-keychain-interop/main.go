// Disposable creator, not a production credential adapter.
package main

import (
	"bufio"
	"crypto/sha256"
	"fmt"
	"os"
	"os/signal"
	"regexp"
	"syscall"
	"time"
)

const missing = -25300

var id = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$`)

func valid(s, a string) bool {
	const sp = "cercano.computeruse-interop.service."
	const ap = "cercano.computeruse-interop.account."
	return len(s) == len(sp)+36 && len(a) == len(ap)+36 && s[:len(sp)] == sp && a[:len(ap)] == ap && id.MatchString(s[len(sp):]) && id.MatchString(a[len(ap):])
}

// Public random selectors seed disposable test bytes, not actual secrets/keys.
func value(s, a, phase string) [32]byte { return sha256.Sum256([]byte(s + "\n" + a + "\n" + phase)) }

type backend interface {
	op(int, [32]byte) int
	getUI() (byte, int)
	setUI(byte) int
}

func status(phase string, s int) bool { fmt.Printf("phase=%s status=%d\n", phase, s); return s == 0 }

// Saved interaction state is restored even when disable/readback fails.
func guarded(b backend, body func() bool) (ok bool) {
	old, s := b.getUI()
	if !status("save-interaction", s) {
		return false
	}
	defer func() {
		restored := status("restore-interaction", b.setUI(old))
		v, s := b.getUI()
		verified := status("verify-restored", s) && v == old
		ok = ok && restored && verified
	}()
	if !status("disable-interaction", b.setUI(0)) {
		return false
	}
	v, s := b.getUI()
	if !status("verify-disabled", s) || v != 0 {
		return false
	}
	return body()
}

// Only successful Add establishes ownership; cleanup stays in this creator.
func lifecycle(b backend, first, second [32]byte, peer func() bool) (ok bool) {
	owned := false
	defer func() {
		if owned {
			s := b.op(3, [32]byte{})
			deleted := status("creator-delete", s)
			if deleted || s == missing {
				m := b.op(0, [32]byte{})
				fmt.Printf("phase=missing-after status=%d\n", m)
				ok = ok && deleted && m == missing
				if m != missing {
					fmt.Println("RESIDUAL/INDETERMINATE: retain exact selectors")
				}
			} else {
				ok = false
				fmt.Println("RESIDUAL: retain exact selectors; no retry or permission workaround")
			}
		}
	}()
	s := b.op(0, [32]byte{})
	fmt.Printf("phase=missing-before status=%d\n", s)
	if s != missing {
		return false
	}
	s = b.op(1, first)
	owned = s == 0
	if !status("create", s) {
		return false
	}
	if !status("creator-read-created", b.op(2, first)) {
		return false
	}
	if !peer() {
		return false
	}
	return status("creator-read-updated", b.op(2, second))
}
func main() {
	if len(os.Args) != 4 || os.Args[1] != "--run-approved" || !valid(os.Args[2], os.Args[3]) {
		fmt.Println("BLOCKED: requires approved harness and exact synthetic selectors")
		os.Exit(2)
	}
	s, a := os.Args[2], os.Args[3]
	fmt.Printf("selectors class=generic-password synchronizable=false service=%s account=%s\n", s, a)
	signals := make(chan os.Signal, 1)
	signal.Notify(signals, syscall.SIGTERM, syscall.SIGINT)
	defer signal.Stop(signals)
	peer := func() bool {
		fmt.Println("READY")
		command := make(chan string, 1)
		go func() {
			scanner := bufio.NewScanner(os.Stdin)
			scanner.Buffer(make([]byte, 64), 64)
			if scanner.Scan() {
				command <- scanner.Text()
			} else {
				command <- "EOF"
			}
		}()
		select {
		case v := <-command:
			return v == "DONE"
		case <-signals:
			return false
		case <-time.After(25 * time.Second):
			return false
		}
	}
	b := native{s, a}
	ok := guarded(b, func() bool { return lifecycle(b, value(s, a, "first"), value(s, a, "second"), peer) })
	if !ok {
		fmt.Println("result=BLOCKED/FAIL (retain selectors if cleanup unconfirmed)")
		os.Exit(1)
	}
	fmt.Println("result=PASS")
}
