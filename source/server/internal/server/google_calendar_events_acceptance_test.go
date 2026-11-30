//go:build darwin || linux

package server

import "testing"

// Explicit fixture-only tool selection; no expansion of the historical matrix.
func TestGoogleCalendarEventsHostAcceptance(t *testing.T) {
	runGoogleHostAcceptance(t, calendarEventsCaseJSON, 1, "--get-events", []googleHostMode{
		{
			name:               "write-grant-is-not-readonly",
			insufficientScopes: []string{"openid", "email", "https://www.googleapis.com/auth/calendar"},
		},
		{
			name: "permission-one-page-and-disconnect",
			wantExactText: `Successfully retrieved 1 events from calendar 'offline-calendar@example.invalid' for fake@example.test:
- "Synthetic planning session" (Starts: 2030-05-06T10:00:00Z [weekday: Monday; ISO weekday: 1], Ends: 2030-05-06T11:00:00Z [weekday: Monday; ISO weekday: 1]) Meeting: https://never-follow.invalid/meeting ID: offline-event_1 | Link: https://www.googleapis.com/calendar/v3/calendars/other/events/other

Next page token: offline-next_2=
Pagination time_min: 2030-05-06T00:00:00Z`,
			journal: singleActionJournal,
		},
	})
}

const calendarEventsCaseJSON = `[{
  "tool":"gcalendar.calendar_tools.get_events",
  "args":{"calendar_id":"offline-calendar@example.invalid","time_min":"2030-05-06T00:00:00Z","time_max":"2030-05-07T00:00:00Z","max_results":2},
  "scopes":["https://www.googleapis.com/auth/calendar.readonly"],
  "method":"GET","origin":"https://www.googleapis.com",
  "path":"/calendar/v3/calendars/offline-calendar%40example.invalid/events",
  "query":{"timeMin":"2030-05-06T00:00:00Z","timeMax":"2030-05-07T00:00:00Z","maxResults":"2","singleEvents":"true","orderBy":"startTime","alt":"json"},
  "body":null
}]`
