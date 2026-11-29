package ui

import (
	"fmt"
	"path/filepath"
)

// latestResumeSelection reads the launcher's publication, not a retained session
// or executable manifest. It never launches a host. Publication is discovery
// only: controls and the subsequent pinned dial still authenticate the exact
// selected identity and freshly acquired ownership epoch.
func latestResumeSelection(previous DevHostSelection) (DevHostSelection, error) {
	if previous.Identity == nil || !filepath.IsAbs(previous.Identity.Store) {
		return DevHostSelection{}, fmt.Errorf("explicit resume requires an absolute selected store")
	}
	latest, err := ReadDevHostSelection(filepath.Join(filepath.Dir(previous.Identity.Store), "current-target.json"))
	if err != nil {
		return DevHostSelection{}, fmt.Errorf("latest host unavailable (no retained-host fallback): %w", err)
	}
	if latest.Identity.Store != previous.Identity.Store || latest.Identity.Contract != previous.Identity.Contract || latest.Identity.Schema != previous.Identity.Schema {
		return DevHostSelection{}, fmt.Errorf("latest host has incompatible store or contract")
	}
	// Publication carries launch bookkeeping but is not delivery authority for
	// that launch's conversation. Resume acquires its own exact epoch.
	latest.LaunchOperation, latest.OperationFile = "", ""
	latest.Conversation, latest.Epoch = "", ""
	return latest, nil
}
