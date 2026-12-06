package agentclient

import (
	"cercano/source/server/pkg/proto"
	"context"
	"errors"
	"fmt"
)

// ErrReleasePending reports that the host accepted the terminal release but
// its durable commit is deferred behind in-flight work draining in the
// background. The quit is not a failure; the host finishes the commit when the
// drain completes. The next attach may need recovery if the host exits first.
var ErrReleasePending = errors.New("release accepted; in-flight writes still draining in the host")

// ReleaseSession intentionally relinquishes this terminal's pinned ownership.
// Close remains transport-only: connection loss must preserve resumability.
func (c *Client) ReleaseSession(ctx context.Context, target *proto.LifecycleIdentity) error {
	if c == nil || c.pinned == nil {
		return nil
	}
	p := c.pinned
	c.connMu.Lock()
	agent := c.agent
	c.connMu.Unlock()
	response, err := agent.LifecycleRelease(ctx, &proto.LifecycleControlRequest{
		Target: target, Source: target,
		Owner: &proto.LifecycleOwner{Conversation: p.ConversationID, Host: p.HostInstance, Epoch: p.OwnershipEpoch},
	})
	if err != nil {
		return err
	}
	if response == nil {
		return fmt.Errorf("session release incomplete")
	}
	if response.Pending {
		return ErrReleasePending
	}
	return nil
}
