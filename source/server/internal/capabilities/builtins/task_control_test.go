package builtins

import (
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/taskrun"
	"context"
	"encoding/json"
	"errors"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestTaskControlsPendingRequestID(t *testing.T) {
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "tasks.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	m, err := taskrun.New(store.(conversation.TaskStore), func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
		if spec.Task == "unrelated" {
			<-ctx.Done()
			return dispatch.Result{}, ctx.Err()
		}
		_, err := spec.BudgetPause(ctx, dispatch.BudgetPause{
			Checkpoint:         json.RawMessage(`{"private_checkpoint":"not-for-task-output"}`),
			OriginalIterations: 1,
			Iterations:         1,
			Partial:            dispatch.Result{Text: "saved partial"},
		})
		return dispatch.Result{Text: "finished"}, err
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer func() {
		closeCtx, cancel := context.WithTimeout(context.Background(), time.Second)
		defer cancel()
		if err := m.Close(closeCtx); err != nil {
			t.Error(err)
		}
	}()
	if err := m.EnableBudgetExtensions(func(context.Context, string) bool { return true }); err != nil {
		t.Fatal(err)
	}
	task, err := m.Launch(ctx, dispatch.Spec{ConversationID: "owner", Task: "synthetic"})
	if err != nil {
		t.Fatal(err)
	}
	var request string
	for request == "" {
		for _, pending := range m.PendingBudgetRequests("owner") {
			if pending.TaskID == task.ID {
				request = pending.Request.ID
			}
		}
		select {
		case <-ctx.Done():
			t.Fatal("synthetic task did not pause")
		case <-time.After(time.Millisecond):
		}
	}
	invoke := func(op, parent string) (*capabilities.Result, error) {
		args, _ := json.Marshal(map[string]any{"task_id": task.ID, "timeout_seconds": 1, "conversation_id": "owner", "request_id": "forged"})
		return TaskControl(op).Execute(ctx, &capabilities.Call{ConversationID: parent, Args: args, Svc: capabilities.Services{Tasks: m}})
	}
	output := func(op, parent string) string {
		t.Helper()
		res, err := invoke(op, parent)
		if err != nil {
			t.Fatal(err)
		}
		if strings.Contains(res.Text, "not-for-task-output") || strings.Contains(res.Text, "pause_json") {
			t.Fatalf("%s leaked private pause state: %s", op, res.Text)
		}
		return res.Text
	}
	for _, op := range []string{"inspect", "wait"} {
		text := output(op, "owner")
		body, note, _ := strings.Cut(text, "\n")
		var rec taskControlRecord
		if err := json.Unmarshal([]byte(body), &rec); err != nil || rec.ID != task.ID || rec.Status != "safe_paused" || rec.RequestID != request || rec.Terminal() {
			t.Fatalf("%s missing exact pending request %q on nonterminal paused task: %s (%v)", op, request, text, err)
		}
		if op == "wait" && !strings.Contains(note, "wait stopped after 1s") {
			t.Fatalf("paused wait did not preserve bounded-wait behavior: %s", text)
		}
	}
	other, err := m.Launch(ctx, dispatch.Spec{ConversationID: "owner", Task: "unrelated"})
	if err != nil {
		t.Fatal(err)
	}
	text := output("list", "owner")
	var rows []taskControlRecord
	if err := json.Unmarshal([]byte(text), &rows); err != nil || len(rows) != 2 || strings.Count(text, `"request_id"`) != 1 {
		t.Fatalf("list did not report exactly one request: %s (%v)", text, err)
	}
	for _, row := range rows {
		if (row.ID == task.ID && row.Status == "safe_paused" && row.RequestID == request) || (row.ID == other.ID && row.RequestID == "") {
			continue
		}
		t.Fatalf("list attached request to the wrong row: %+v", row)
	}
	if _, err := invoke("inspect", "foreign"); !errors.Is(err, conversation.ErrTaskNotFound) {
		t.Fatalf("foreign inspect with forged parent: %v", err)
	}
	if text := output("list", "foreign"); strings.Contains(text, task.ID) || strings.Contains(text, `"request_id"`) {
		t.Fatalf("foreign list leaked task or request: %s", text)
	}
	paused, err := m.Inspect(ctx, "owner", task.ID)
	if err != nil {
		t.Fatal(err)
	}
	reviewer, err := m.BindBudgetReviewer("owner")
	if err != nil {
		t.Fatal(err)
	}
	if err := reviewer.Decide(ctx, task.ID, request, false); err != nil {
		t.Fatal(err)
	}
	// Model a read racing the decision: even an earlier safe_paused record
	// must not carry the old ID once the trusted pending request was cleared.
	stale := taskControlOutput(&capabilities.Call{ConversationID: "owner", Svc: capabilities.Services{Tasks: m}}, paused).(taskControlRecord)
	if stale.Status != "safe_paused" || stale.RequestID != "" {
		t.Fatalf("stale pause snapshot retained decided request: %+v", stale)
	}
	for _, op := range []string{"inspect", "wait", "list"} {
		if text := output(op, "owner"); strings.Contains(text, `"request_id"`) {
			t.Fatalf("%s retained decided request: %s", op, text)
		}
	}
}

func TestTaskControlsRequireTrustedScope(t *testing.T) {
	for _, op := range []string{"list", "inspect", "wait", "stop"} {
		t.Run(op, func(t *testing.T) {
			_, err := TaskControl(op).Execute(context.Background(), &capabilities.Call{Args: json.RawMessage(`{"conversation_id":"forged","task_id":"guessed"}`)})
			if err == nil || !strings.Contains(err.Error(), "trusted per-chat binding missing") {
				t.Fatalf("unbound request: %v", err)
			}
		})
	}
}

// A wait deadline is a normal bounded-wait outcome, not a task error: the
// capability must return the task's current status as a normal result so quiet
// UI does not leak a timeout error row, while owner cancellation stays an error.
func TestTaskWaitDeadlineReportsStatusNotError(t *testing.T) {
	ctx := context.Background()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "tasks.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	release := make(chan struct{})
	m, err := taskrun.New(store.(conversation.TaskStore), func(ctx context.Context, s dispatch.Spec) (dispatch.Result, error) {
		select {
		case <-release:
			return dispatch.Result{Text: "done"}, nil
		case <-ctx.Done():
			return dispatch.Result{}, ctx.Err()
		}
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer close(release)
	defer func() {
		c, cancel := context.WithTimeout(ctx, time.Second)
		defer cancel()
		if err := m.Close(c); err != nil {
			t.Error(err)
		}
	}()
	accepted, err := m.Launch(ctx, dispatch.Spec{ConversationID: "owner", Task: "fixture"})
	if err != nil {
		t.Fatal(err)
	}
	args, _ := json.Marshal(map[string]any{"task_id": accepted.ID, "conversation_id": "owner", "timeout_seconds": 1})
	res, err := TaskControl("wait").Execute(ctx, &capabilities.Call{ConversationID: "owner", Args: args, Svc: capabilities.Services{Tasks: m}})
	if err != nil {
		t.Fatalf("wait deadline must not be an error: %v", err)
	}
	text := ""
	if res != nil {
		text = res.Text
	}
	if !strings.Contains(text, `"status":"running"`) && !strings.Contains(text, `"status":"accepted"`) {
		t.Fatalf("wait timeout should return current task status, got %q", text)
	}
	if !strings.Contains(text, "wait stopped") {
		t.Fatalf("wait timeout result should note the bounded wait ended, got %q", text)
	}
	if strings.Contains(text, `"error"`) {
		t.Fatalf("wait timeout must not fabricate a task error, got %q", text)
	}
}

func TestTaskControlsChatIsolationAndCancellation(t *testing.T) {
	ctx := context.Background()
	store, err := conversation.Open(filepath.Join(t.TempDir(), "tasks.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	release := make(chan struct{})
	m, err := taskrun.New(store.(conversation.TaskStore), func(ctx context.Context, s dispatch.Spec) (dispatch.Result, error) {
		select {
		case <-release:
			return dispatch.Result{Text: "done"}, nil
		case <-ctx.Done():
			return dispatch.Result{}, ctx.Err()
		}
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer func() {
		c, cancel := context.WithTimeout(ctx, time.Second)
		defer cancel()
		if err := m.Close(c); err != nil {
			t.Error(err)
		}
	}()
	accepted, err := m.Launch(ctx, dispatch.Spec{ConversationID: "owner", Task: "fixture"})
	if err != nil {
		t.Fatal(err)
	}
	invoke := func(ctx context.Context, op, parent string) (*capabilities.Result, error) {
		args, _ := json.Marshal(map[string]any{"task_id": accepted.ID, "conversation_id": "owner"})
		return TaskControl(op).Execute(ctx, &capabilities.Call{ConversationID: parent, Args: args, Svc: capabilities.Services{Tasks: m}})
	}
	checkForeign := func() {
		t.Helper()
		for _, op := range []string{"inspect", "wait", "stop"} {
			if _, err := invoke(ctx, op, "foreign"); !errors.Is(err, conversation.ErrTaskNotFound) {
				t.Fatalf("foreign %s: %v", op, err)
			}
		}
		rows, err := m.List(ctx, "foreign", 20)
		if err != nil || len(rows) != 0 {
			t.Fatalf("foreign list: %v %v", rows, err)
		}
	}
	checkForeign()
	canceled, cancel := context.WithCancel(ctx)
	cancel()
	if _, err := invoke(canceled, "wait", "owner"); !errors.Is(err, context.Canceled) {
		t.Fatalf("canceled wait: %v", err)
	}
	record, err := m.Inspect(ctx, "owner", accepted.ID)
	if err != nil || record.Terminal() {
		t.Fatalf("wait canceled execution: %+v %v", record, err)
	}
	close(release)
	deadline, cancel := context.WithTimeout(ctx, time.Second)
	defer cancel()
	if _, err := invoke(deadline, "wait", "owner"); err != nil {
		t.Fatal(err)
	}
	checkForeign()
	if _, err := invoke(ctx, "inspect", "owner"); err != nil {
		t.Fatal(err)
	}
}
