package dispatch

import (
	"crypto/sha256"
	"encoding/json"
	"fmt"

	"cercano/source/server/pkg/config"
)

// ExecutionDescriptor is host-authored safe-point configuration, not a tool input.
// It contains only values: never providers, callbacks, credentials or contexts.
// Current host routing and permission services must still authorize execution.
type ExecutionDescriptor struct {
	System                                   string
	ToolPermissions                          map[string]string
	Version                                  int
	TaskID, ParentID, ChildID, Task, WorkDir string
	ReadOnly, LocalOffload                   bool
	Role                                     Role
	RoutingTask                              config.Task
	Tier, FallbackTier                       config.Tier
	ModelOverride, Source                    string
	Iterations, Tokens                       int
	Tools                                    []string
	Provider, Model, Profile, Destination    string
	IsCloud                                  bool
	Digest                                   string
}

func (d ExecutionDescriptor) checksum() string {
	d.Digest = ""
	b, _ := json.Marshal(d)
	return fmt.Sprintf("%x", sha256.Sum256(b))
}
func (d *ExecutionDescriptor) Seal() { d.Digest = d.checksum() }
func (d ExecutionDescriptor) Validate() error {
	if d.Version != 1 || d.ParentID == "" || d.ChildID == "" || d.TaskID == "" || d.Task == "" || len(d.Tools) == 0 || d.Provider == "" || d.Model == "" || d.Digest != d.checksum() {
		return fmt.Errorf("resume unavailable: invalid or unsupported execution descriptor; safe pause and partial evidence retained")
	}
	return nil
}
func (d ExecutionDescriptor) Spec() Spec {
	tokens := d.Tokens
	if tokens == 0 {
		tokens = config.UnlimitedDispatchTokenBudget
	}
	return Spec{Mode: Agentic, Role: d.Role, RoutingTask: d.RoutingTask, Tier: d.Tier, FallbackTier: d.FallbackTier, ModelOverride: d.ModelOverride, Source: d.Source, Task: d.Task, WorkDir: d.WorkDir, ConversationID: d.ParentID, SubConversationID: d.ChildID, Tools: append([]string(nil), d.Tools...), ReadOnly: d.ReadOnly, LocalOffload: d.LocalOffload, MaxIterations: d.Iterations, TokenBudget: tokens}
}

// RestartContinuation is a host-only single-claim input to the ordinary trusted
// engine/service constructors. It must never be exposed in dispatch's schema.
type RestartContinuation struct {
	Descriptor         ExecutionDescriptor
	Checkpoint         []byte
	Iterations, Tokens int
}
