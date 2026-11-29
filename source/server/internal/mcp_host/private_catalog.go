package mcphost

import (
	"context"
	"sync"

	"cercano/source/server/internal/agenttools"
)

// PrivateCatalog attaches only an exact audited catalog using the ordinary MCP
// PermW/OriginMCP adapter. It exposes no direct execution API or restart path.
type PrivateCatalog struct {
	once  sync.Once
	close func()
}

func (p *PrivateCatalog) Close() error { p.once.Do(p.close); return nil }

func AttachPrivateCatalog(ctx context.Context, owner *OwnedPrivateHTTP, reg *agenttools.Registry, ids []string) (*PrivateCatalog, error) {
	if owner == nil || reg == nil || len(ids) == 0 {
		return nil, errHTTP
	}
	c, err := dial(ctx, owner.Transport())
	if err != nil {
		return nil, errHTTP
	}
	c.http = true
	names := []string{}
	p := &PrivateCatalog{close: func() {
		for _, n := range names {
			reg.Unregister(n)
		}
		_ = c.close()
	}}
	tools, err := c.listTools(ctx)
	if err != nil {
		p.Close()
		return nil, errHTTP
	}
	allowed := map[string]bool{}
	for _, id := range ids {
		if id == "" || allowed[id] {
			p.Close()
			return nil, errHTTP
		}
		allowed[id] = true
	}
	if len(tools) != len(allowed) {
		p.Close()
		return nil, errHTTP
	}
	for _, t := range tools {
		if !allowed[t.Name] {
			p.Close()
			return nil, errHTTP
		}
		delete(allowed, t.Name)
	}
	for _, t := range tools {
		tool := newMCPTool("google-private", t, func(call context.Context) (*conn, error) {
			if ctx.Err() != nil || call.Err() != nil {
				return nil, errHTTP
			}
			return c, nil
		})
		if reg.Register(tool) != nil {
			p.Close()
			return nil, errHTTP
		}
		names = append(names, tool.Name())
	}
	return p, nil
}
