//go:build darwin && cgo

package brewrestart

import (
	"context"
	"errors"
	"net/netip"
	"path/filepath"
	"syscall"
	"testing"
)

// Only the exact proven incarnation is excluded. Its children and every other
// process of the generation still refuse, and the default excludes nothing.
func TestPreparedAbsenceExactSelf(t *testing.T) {
	const image = "/prepared/cercano"
	self := Identity{PID: 10, UID: 501, StartSeconds: 5, StartMicroseconds: 6, Executable: image}
	reused := self
	reused.StartMicroseconds++
	host := []string{image, "development-host", "--host", "d"}
	for _, tc := range []struct {
		name    string
		self    *Identity
		pids    []int
		now     Identity
		cause   error
		present bool
	}{
		{"self", &self, []int{10}, self, nil, false},
		{"strict-default", nil, []int{10}, self, nil, true},
		{"self-and-other", &self, []int{10, 11}, self, nil, true},
		{"other-first", &self, []int{9, 10}, self, nil, true},
		{"reused-pid", &self, []int{10}, reused, nil, true},
		{"identity-unavailable", &self, []int{10}, Identity{}, syscall.EPERM, true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			err := verifyPreparedWritersAbsentExcept(context.Background(), "/prepared", tc.self,
				func() ([]int, error) { return tc.pids, nil },
				func(pid int) (string, []string, error) {
					if pid != 10 {
						return image, []string{image, "worker", "--socket", "s"}, nil
					}
					return image, host, nil
				},
				func(pid int) (Identity, error) {
					if pid != 10 {
						return Identity{PID: pid, ParentPID: 10, UID: 501, StartSeconds: 7, Executable: image}, nil
					}
					return tc.now, tc.cause
				}, unreadableMap)
			if errors.Is(err, ErrPreparedProcessPresent) != tc.present || (err != nil) != tc.present {
				t.Fatalf("present=%v, got %v", tc.present, err)
			}
		})
	}
}

// This test process is not a prepared destination host, so it proves nothing.
func TestPreparedDestinationSelfRequiresProof(t *testing.T) {
	id, err := Inspect(syscall.Getpid())
	if err != nil {
		t.Fatal(err)
	}
	endpoint := netip.MustParseAddrPort("127.0.0.1:1")
	for _, tc := range []struct{ generation, host string }{
		{filepath.Dir(id.Executable), ""},
		{filepath.Dir(id.Executable), "d"},
		{"/prepared", "d"},
	} {
		if got, err := preparedDestinationSelf(tc.generation, tc.host, endpoint); err == nil {
			t.Fatalf("unproven self accepted: %+v", got)
		}
	}
}
