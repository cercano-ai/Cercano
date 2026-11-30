//go:build darwin || linux

package server

import "testing"

// Explicitly selected for this test only; neither existing host inventory grows.
func TestGoogleSheetsAddHostAcceptance(t *testing.T) {
	runGoogleHostAcceptance(t, sheetsAddCaseJSON, 1, "--sheets-add", []googleHostMode{
		{name: "success", wantSuccessText: "Successfully created sheet ' Offline café ' (ID: 12345) in spreadsheet offline-sheet", journal: singleActionJournal},
		{name: "ambiguous-post-send", flag: "--ambiguous", wantError: true, journal: singleActionJournal},
	})
}

const sheetsAddCaseJSON = `[{
  "tool":"gsheets.sheets_tools.create_sheet",
  "args":{"spreadsheet_id":"offline-sheet","sheet_name":" Offline café "},
  "scopes":["https://www.googleapis.com/auth/spreadsheets"],
  "method":"POST","origin":"https://sheets.googleapis.com",
  "path":"/v4/spreadsheets/offline-sheet:batchUpdate",
  "query":{"alt":"json"},
  "body":{"requests":[{"addSheet":{"properties":{"title":" Offline café "}}}]}
}]`
