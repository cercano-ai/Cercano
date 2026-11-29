//go:build !darwin && !linux

package mcphost

import (
	"context"
	"testing"
)

func TestPrivateUnsupported(t *testing.T) {
	if p, err := StartOwnedPrivateHTTP(context.Background(), OwnedPrivateConfig{}); p != nil || err != errHTTP {
		t.Fatal("unsupported transport did not fail closed")
	}
}
