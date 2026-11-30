package cua

import (
	"context"
	"errors"
	"testing"
)

type fakeExchange func(context.Context, string, []byte, int) ([]byte, error)

func (f fakeExchange) CallTool(c context.Context, n string, a []byte, m int) ([]byte, error) {
	return f(c, n, a, m)
}
func TestExecutePreflight(t *testing.T) {
	r := WindowObservationRequest{Target: WindowTarget{1, 2}, SessionLabel: "session", Limits: ObservationLimits{64, 10, 4, 100}, IncludeAccessibilityTree: true}
	l := ResultLimits{4096, 4, 1024, 64, 64, 4096}
	calls := 0
	raw := []byte("secret")
	x := fakeExchange(func(context.Context, string, []byte, int) ([]byte, error) { calls++; return raw, errors.New("secret") })
	if _, e := ExecuteWindowObservation(context.Background(), x, r, ResultLimits{}); e != ErrResultLimits {
		t.Fatal(e)
	}
	bad := r
	bad.Limits.AXTimeoutMS = 0
	if _, e := ExecuteWindowObservation(context.Background(), x, bad, l); e != ErrInvalidLimits {
		t.Fatal(e)
	}
	c, cancel := context.WithCancel(context.Background())
	cancel()
	if _, e := ExecuteWindowObservation(c, x, r, l); e != ErrExchange {
		t.Fatal(e)
	}
	if calls != 0 {
		t.Fatal("invalid input exchanged")
	}
	if _, e := ExecuteWindowObservation(context.Background(), x, r, l); e != ErrExchange || calls != 1 {
		t.Fatal("raw error or retry")
	}
	for _, b := range raw {
		if b != 0 {
			t.Fatal("error buffer retained")
		}
	}
}

func TestExecuteWindowObservationInvalidUTF8Session(t *testing.T) {
	for name, value := range invalidIdentityStrings() {
		t.Run(name, func(t *testing.T) {
			r := validRequest()
			r.SessionLabel = value
			calls := 0
			x := fakeExchange(func(context.Context, string, []byte, int) ([]byte, error) {
				calls++
				return nil, errors.New("must not exchange")
			})
			limits := ResultLimits{4096, 4, 1024, 64, 64, 4096}
			if _, err := ExecuteWindowObservation(context.Background(), x, r, limits); err != ErrInvalidSession {
				t.Fatalf("unexpected error: %v", err)
			}
			if calls != 0 {
				t.Fatal("invalid session exchanged")
			}
		})
	}
}
