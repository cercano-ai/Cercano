//go:build !darwin && !linux

package credentials

import (
	"cercano/source/server/internal/secrets"
	"context"
	"errors"
	"testing"
)

func TestGoogleUnsupportedAuthorityFailsClosed(t *testing.T) {
	if _, err := newGoogleStore(context.Background(), secrets.NewMemory(), "test", t.TempDir(), secrets.Options{}); !errors.Is(err, ErrCoordination) {
		t.Fatalf("unsupported authority did not fail closed: %v", err)
	}
}
