//go:build !darwin || !cgo

package brewrestart

import (
	"context"
	"fmt"
	"net/netip"
)

func VerifyPreparedWritersAbsent(context.Context, string, string) error {
	return fmt.Errorf("prepared writer containment requires Darwin kernel process attribution")
}

func VerifyPreparedWritersAbsentExceptSelf(ctx context.Context, generation, store, _ string, _ netip.AddrPort) error {
	return VerifyPreparedWritersAbsent(ctx, generation, store)
}
