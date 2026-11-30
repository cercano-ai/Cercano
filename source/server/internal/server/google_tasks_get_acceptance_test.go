//go:build darwin || linux

package server

import "testing"

// Explicit selection for this fixture only; the historical matrix stays at 15.
func TestGoogleTasksGetHostAcceptance(t *testing.T) {
	runGoogleHostAcceptance(t, tasksGetCaseJSON, 1, "--get-task", []googleHostMode{
		{
			name:               "write-grant-is-not-readonly",
			insufficientScopes: []string{"openid", "email", "https://www.googleapis.com/auth/tasks"},
		},
		{
			name: "permission-and-disconnect",
			wantSuccessText: `- Notes: Offline task notes
- Self Link: https://tasks.googleapis.com/tasks/v1/lists/other-list/tasks/other-task
- Web View Link: https://never-follow.invalid/view`,
			journal: singleActionJournal,
		},
	})
}

const tasksGetCaseJSON = `[{
  "tool":"gtasks.tasks_tools.get_task",
  "args":{"task_list_id":"offline-list_1","task_id":"offline-task_2"},
  "scopes":["https://www.googleapis.com/auth/tasks.readonly"],
  "method":"GET","origin":"https://tasks.googleapis.com",
  "path":"/tasks/v1/lists/offline-list_1/tasks/offline-task_2",
  "query":{"alt":"json"},"body":null
}]`
