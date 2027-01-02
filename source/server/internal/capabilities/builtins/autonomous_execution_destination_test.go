package builtins

import (
	"context"
	"database/sql"
	"encoding/json"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/conversation"
)

// A requested new chat can only be honored by the host's new-chat route. If the
// capability itself runs (an in-place Allow, a preauthorized call), it must
// refuse rather than start the run in this chat.
func TestRequestAutonomousExecution_NewChatDestinationNeverRunsInPlace(t *testing.T) {
	store, err := conversation.Open(":memory:")
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	ctx := context.Background()
	if err := store.EnsureConversation(ctx, "conv", "/proj", "model"); err != nil {
		t.Fatal(err)
	}
	entered := false
	_, err = RequestAutonomousExecution().Execute(ctx, &capabilities.Call{
		ConversationID: "conv",
		Args:           []byte(`{"effort":"efforts/demo","goal":"ship","destination":"new_chat"}`),
		Svc:            capabilities.Services{Autonomy: store, EnterProfile: func(string, string) error { entered = true; return nil }},
	})
	if err == nil {
		t.Fatal("new_chat destination executed in this chat")
	}
	for _, want := range []string{"new chat", "Nothing is executing", "dispatch"} {
		if !strings.Contains(err.Error(), want) {
			t.Errorf("refusal lacks %q: %v", want, err)
		}
	}
	if entered {
		t.Fatal("entered autonomous mode")
	}
	if _, err := store.GetActiveAutonomyRun(ctx, "conv"); err != sql.ErrNoRows {
		t.Fatalf("run created: %v", err)
	}
}

func TestRequestAutonomousExecution_RejectsUnknownDestination(t *testing.T) {
	_, err := RequestAutonomousExecution().Execute(context.Background(), &capabilities.Call{
		Args: []byte(`{"goal":"ship","destination":"elsewhere"}`),
		Svc:  capabilities.Services{EnterProfile: func(string, string) error { t.Fatal("entered"); return nil }},
	})
	if err == nil || !strings.Contains(err.Error(), "destination") {
		t.Fatalf("unknown destination: %v", err)
	}
}

func TestRequestedExecutionDestination(t *testing.T) {
	for args, want := range map[string]string{
		`{"goal":"g"}`:                           "",
		`{"goal":"g","destination":""}`:          "",
		`{"goal":"g","destination":"new_chat"}`:  DestinationNewChat,
		`{"goal":"g","destination":" new_chat"}`: DestinationNewChat,
		`not json`:                               "",
	} {
		if got := RequestedExecutionDestination(json.RawMessage(args)); got != want {
			t.Errorf("%s: %q, want %q", args, got, want)
		}
	}
}

func TestRequestAutonomousExecution_DocumentsNewChatDestination(t *testing.T) {
	c := RequestAutonomousExecution()
	var schema struct {
		Properties map[string]struct {
			Enum        []string `json:"enum"`
			Description string   `json:"description"`
		} `json:"properties"`
		Required []string `json:"required"`
	}
	if err := json.Unmarshal([]byte(c.Schema()), &schema); err != nil {
		t.Fatal(err)
	}
	d := schema.Properties["destination"]
	if len(d.Enum) != 1 || d.Enum[0] != "new_chat" {
		t.Fatalf("destination enum = %v", d.Enum)
	}
	for _, r := range schema.Required {
		if r == "destination" {
			t.Fatal("destination must stay optional")
		}
	}
	for _, want := range []string{"explicitly", "new chat", "dispatch", "manual", "Nothing"} {
		if !strings.Contains(d.Description+c.Description(), want) {
			t.Errorf("docs lack %q", want)
		}
	}
	for field, want := range map[string]string{"plan_path": "relative to the project", "spec_path": "relative to the project"} {
		if !strings.Contains(schema.Properties[field].Description, want) {
			t.Errorf("%s doc lacks %q", field, want)
		}
	}
}
