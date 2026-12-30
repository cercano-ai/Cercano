package agentclient

import (
	"testing"

	"cercano/source/server/pkg/proto"
)

func TestEditPermissions(t *testing.T) {
	for _, tc := range []struct {
		name            string
		permissions     *proto.ConfigEditPermissions
		pinned          bool
		tools, shutdown bool
	}{
		{"ordinary", &proto.ConfigEditPermissions{AllFields: true}, true, true, true},
		{"limited", &proto.ConfigEditPermissions{EditableFields: []string{"tool_loop_max_iterations"}}, true, true, false},
		{"frozen", &proto.ConfigEditPermissions{}, false, false, false},
		{"legacy", nil, false, true, true},
		{"legacy pinned", nil, true, true, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var c Config
			c.EditRestricted, c.EditableFields = editPermissions(tc.permissions, tc.pinned)
			if c.CanEdit("tool_loop_max_iterations") != tc.tools || c.CanEdit("agent_shutdown_on_last_client") != tc.shutdown {
				t.Fatalf("permissions: %+v", c)
			}
		})
	}
}
