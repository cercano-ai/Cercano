package ui

import (
	"context"
	"fmt"

	"cercano/source/server/pkg/agentclient"
)

// The agent owns admission, acquisition and persistence. The independently
// installed CLI only selects an executable and consumes its existing binding.
//
// newInstance starts a separate host instance of the same build instead of
// reusing the running one: recovery flows use it when the current host is
// stuck holding a conversation, so a fresh destination can take it over while
// the old host and its conversations stay untouched.
func SelectInstalledSession(ctx context.Context, state, runtime string, newInstance bool) (string, error) {
	path, err := agentclient.SelectInstalledSession(ctx, state, runtime, newInstance)
	if err != nil {
		return "", err
	}
	selection, err := ReadDevHostSelection(path)
	if err != nil {
		return "", err
	}
	if selection.Fixture {
		return "", fmt.Errorf("installed agent returned a fixture selection")
	}
	return path, nil
}
