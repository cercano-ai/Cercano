//go:build darwin || linux

package server

import "testing"

// Test-only capability; not part of either previously accepted tool inventory.
func TestGoogleDriveMetadataHostAcceptance(t *testing.T) {
	runGoogleHostAcceptance(t, driveMetadataCaseJSON, 1, "", []googleHostMode{
		{name: "shortcut-local-success", flag: "--drive-success", journal: driveMetadataJournal(true)},
		{name: "get-failure", flag: "--drive-get-failure", wantError: true, journal: driveMetadataJournal(false)},
		{name: "ambiguous-patch", flag: "--drive-ambiguous-patch", wantError: true, journal: driveMetadataJournal(true)},
	})
}

const driveMetadataCaseJSON = `[{
  "tool": "gdrive.drive_tools.update_drive_file",
  "args": {"file_id":"offline-shortcut", "name":"Renamed shortcut", "description":"Synthetic shortcut description"},
  "scopes": ["https://www.googleapis.com/auth/drive.file"]
}]`

func driveMetadataJournal(withPatch bool) func(sevenAppCase) ([]map[string]any, []map[string]any) {
	return func(tc sevenAppCase) (attempts, actions []map[string]any) {
		const fields = "name, description, mimeType, parents, starred, trashed, webViewLink, writersCanShare, copyRequiresWriterPermission, properties"
		add := func(method, fieldList string, body any) {
			attempts = append(attempts, map[string]any{"event": "resource_attempt", "method": method})
			actions = append(actions, map[string]any{
				"tool": tc.Tool, "method": method, "origin": "https://www.googleapis.com",
				"path":  "/drive/v3/files/offline-shortcut",
				"query": map[string]any{"supportsAllDrives": "true", "alt": "json", "fields": fieldList},
				"body":  body,
			})
		}
		add("GET", "id, mimeType, parents, shortcutDetails(targetId, targetMimeType), "+fields, nil)
		if withPatch {
			add("PATCH", "id, "+fields, map[string]any{"name": tc.Args["name"], "description": tc.Args["description"]})
		}
		return attempts, actions
	}
}
