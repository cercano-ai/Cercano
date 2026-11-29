//go:build !darwin

package mcpstdio

import "context"

// Production process ownership is currently supported only on Darwin.
func NewProcess(context.Context, string, string, Limits) (*Exchange, error) { return nil, ErrConfig }
