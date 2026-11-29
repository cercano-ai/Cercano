//go:build !darwin && !linux

package mcphost

import "context"

func StartOwnedPrivateHTTP(context.Context, OwnedPrivateConfig) (*OwnedPrivateHTTP, error) {
	return nil, errHTTP
}
