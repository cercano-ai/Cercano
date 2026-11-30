//go:build !darwin

package mcpstdio

import "context"

// Production process ownership is currently supported only on Darwin.
func NewProcess(context.Context, LaunchConfig, Limits) (*Exchange, error) { return nil, ErrConfig }
