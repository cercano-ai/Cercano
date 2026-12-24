package builtins

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"

	"cercano/source/server/internal/capabilities"
)

// restartAgentCap bounces the singleton agent process: it drains in-flight
// turns, stops runtime children (llama-server instances), and exits. Who
// relaunches a fresh agent afterwards depends on the startup mode, and the
// result text must tell the truth about it:
//
//   - ordinary installs: the CLI's reconnect loop auto-launches a fresh agent,
//     so attached CLIs reconnect on their own — no user action needed.
//   - development generation hosts: attached CLIs hold pinned sessions that
//     never relaunch a host, and no supervisor daemon exists. Nothing restarts
//     the host until the user runs the launcher again — in practice, by
//     restarting the CLI.
//
// The bounce is asynchronous: the RestartAgent hook only SCHEDULES the shutdown
// (a self-SIGTERM after a short delay) and returns immediately, so this Result
// flushes back to the model and the confirming CLI before the listener closes.
// Nothing here waits for the exit — the process is gone by the time the
// delay elapses.
type restartAgentCap struct{}

// RestartAgent constructs the restart_agent capability. X-tier (disruptive: the
// bounce severs every in-flight turn and every attached CLI's connection), so
// it always confirms at the y/n/d/c gate even under tiered bypass. Agent
// surface only — restarting the host process from an external MCP client is not
// meaningful.
func RestartAgent() capabilities.Capability { return restartAgentCap{} }

// restartAgentDefaultFollowUp is the ordinary-install truth: the CLI reconnect
// loop relaunches a fresh agent, so no user action is needed. A development
// generation host overrides it through Services.RestartAgentNotice.
const restartAgentDefaultFollowUp = "the connection will drop and the CLI reconnect loop will relaunch a fresh agent momentarily"

func (restartAgentCap) Name() string                   { return "restart_agent" }
func (restartAgentCap) Tier() capabilities.Tier        { return capabilities.TierX }
func (restartAgentCap) Surfaces() capabilities.Surface { return capabilities.SurfaceAgent }
func (restartAgentCap) Description() string {
	return "Restart the singleton agent process: drains in-flight turns, stops runtime (llama-server) children, and exits. Ordinary installs: the CLI reconnect loop relaunches a fresh agent automatically. Development-host (pinned dev sessions): nothing relaunches it — restart the CLI so the launcher starts a fresh host. Disruptive — severs every in-flight turn and every attached CLI connection; always confirms. Use after rebuilding the agent binary or to clear accumulated runtime state. Args: {reason?: string}."
}

func (restartAgentCap) Schema() capabilities.Schema {
	return capabilities.Schema(`{"type":"object","properties":{"reason":{"type":"string","description":"Optional short reason for the restart, recorded in the agent log."}}}`)
}

func (restartAgentCap) Execute(ctx context.Context, call *capabilities.Call) (*capabilities.Result, error) {
	var a struct {
		Reason string `json:"reason"`
	}
	if len(call.Args) > 0 {
		if err := json.Unmarshal(call.Args, &a); err != nil {
			return nil, fmt.Errorf("restart_agent: parse args: %w", err)
		}
	}
	reason := strings.TrimSpace(a.Reason)
	if reason == "" {
		reason = "agent-requested restart"
	}
	if call.Svc.RestartAgent == nil {
		return nil, errors.New("restart_agent: agent restart is not available in this context")
	}
	if err := call.Svc.RestartAgent(reason); err != nil {
		return nil, fmt.Errorf("restart_agent: %w", err)
	}
	// Follow-up text is mode-aware: the ordinary-install truth (CLI reconnect
	// loop relaunches) is wrong for pinned dev-host sessions, where nothing
	// relaunches the host. Services.RestartAgentNotice carries the
	// startup-mode truth; empty means the ordinary default.
	followUp := call.Svc.RestartAgentNotice
	if followUp == "" {
		followUp = restartAgentDefaultFollowUp
	}
	return capabilities.NewTextResult("agent restart scheduled (" + reason + ") — " + followUp + "."), nil
}
