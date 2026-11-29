//go:build darwin || linux

package mcphost

import (
	"context"
	"testing"

	"cercano/source/server/internal/agenttools"
)

func TestPrivateCatalogExactPolicyAndCleanup(t *testing.T) {
	for _, ids := range [][]string{{"echo"}, {"other"}, {"echo", "other"}, {"echo", "echo"}} {
		root := privateTestRoot(t)
		ctx, cancel := context.WithCancel(context.Background())
		owner, err := StartOwnedPrivateHTTP(ctx, privateTestConfig(t, root, "normal"))
		if err != nil {
			cancel()
			t.Fatal(err)
		}
		reg := agenttools.NewRegistry()
		catalog, err := AttachPrivateCatalog(ctx, owner, reg, ids)
		if len(ids) == 1 && ids[0] == "echo" {
			if err != nil {
				t.Fatal(err)
			}
			tools := reg.All()
			if len(tools) != 1 || tools[0].Permission() != agenttools.PermW || tools[0].(interface{ Origin() agenttools.Origin }).Origin() != agenttools.OriginMCP {
				t.Fatal("permission boundary")
			}
			cancel()
			catalog.Close()
			catalog.Close()
		} else if err == nil {
			catalog.Close()
			t.Fatal("accepted unaudited catalog")
		}
		cancel()
		owner.Close()
		if len(reg.All()) != 0 {
			t.Fatal("retained catalog")
		}
		assertPrivateClean(t, root)
	}
}
