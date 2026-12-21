package main

import (
	"context"
	"fmt"

	cliui "cercano/source/clients/cli/internal/ui"
	"cercano/source/server/pkg/agentclient"
)

func selectInstalledSession(ctx context.Context, state, runtime string) (string, error) {
	path, err := agentclient.SelectInstalledSession(ctx, state, runtime)
	if err != nil {
		return "", err
	}
	selection, err := cliui.ReadDevHostSelection(path)
	if err != nil {
		return "", err
	}
	if selection.Fixture {
		return "", fmt.Errorf("installed agent returned a fixture selection")
	}
	return path, nil
}
