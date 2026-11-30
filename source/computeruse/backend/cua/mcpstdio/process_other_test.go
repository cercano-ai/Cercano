//go:build !darwin

package mcpstdio

import (
	"context"
	"testing"
)

func TestProcessUnsupported(t *testing.T) {
	e, err := NewProcess(context.Background(), LaunchConfig{Executable: "/fake-test-executable", Socket: "/fake-socket", Environment: []string{}}, limits())
	if e != nil || err != ErrConfig {
		t.Fatalf("unsupported platform: %v %v", e, err)
	}
}
