package main

import "cercano/source/server/pkg/agentclient"

func discoverInstalledEntry() (bool, error) {
	return agentclient.DiscoverInstalledEntry()
}
