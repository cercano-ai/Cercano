package main

import (
	"context"
	"crypto/sha256"
	"flag"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

// serveDesktopRestartHost is one of two successive chat-bound hosts over the same
// state, for the desktop's NewChatRestartWindowTests. The desktop kills the first.
// The host's ID is in this process's arguments, as in production, so the second
// host proves the first one dead with the production recovery guard.
func serveDesktopRestartHost(t *testing.T, root string, script *newChatScript, ready func(map[string]string)) {
	args := flag.Args() // --host=<32 hex digits> <chat this host opens for the desktop>
	if len(args) != 2 || !strings.HasPrefix(args[0], "--host=") {
		t.Fatalf("host and chat required: %q", args)
	}
	host, chat := strings.TrimPrefix(args[0], "--host="), args[1]
	state, generation, resources := filepath.Join(root, "agent"), filepath.Join(root, "generation"), filepath.Join(root, "r")
	hosts := filepath.Join(state, "hosts")
	contract := conversation.DevelopmentCoexistenceDeclaration()
	id := &pb.LifecycleIdentity{Build: "restart-fixture", Host: host, Store: filepath.Join(state, "conversations.db"),
		Contract: contract.Contract, Schema: int32(contract.SchemaVersion)}
	configPath := filepath.Join(state, "config.yaml")
	_, err := os.Stat(state)
	restarted := err == nil
	if !restarted {
		for _, dir := range []string{state, generation, resources, hosts} {
			if err := os.Mkdir(dir, 0o700); err != nil {
				t.Fatal(err)
			}
		}
		if err := conversation.PrepareDevelopmentStore(t.Context(), id.Store); err != nil {
			t.Fatal(err)
		}
		for path, body := range map[string]string{configPath: "worker_idle_timeout_seconds: -1\nopen_runtime: llama_server\n",
			filepath.Join(generation, "manifest.json"): `{"test":true}`, filepath.Join(generation, "cercano"): "not executed"} {
			if err := os.WriteFile(path, []byte(body), 0o700); err != nil {
				t.Fatal(err)
			}
		}
		cfg, err := config.Load(configPath)
		if err != nil {
			t.Fatal(err)
		}
		cfg.ExecutionMode = "in_process"
		cfg.LlamaServer.Enabled = true // only marks the scripted open provider ready; the runtime is a fake
		cfg.OpenModel = "fixture-model"
		if err := config.Save(cfg, configPath); err != nil {
			t.Fatal(err)
		}
	}

	// The records the launcher writes for each host.
	base := filepath.Join(hosts, fmt.Sprintf("%x-%s", sha256.Sum256([]byte(generation)), host))
	if err := devhostauth.Create(base + ".token"); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(base+".lock", nil, 0o600); err != nil {
		t.Fatal(err)
	}
	if err := launchExclusive(base+".starting", map[string]string{"host": host, "generation": generation, "config_authority": configPath}); err != nil {
		t.Fatal(err)
	}
	auth, err := devhostauth.Load(host, base+".token")
	if err != nil {
		t.Fatal(err)
	}
	o := developmentHostOptions{State: state, Generation: generation, Host: host, RuntimeRoot: resources, Identity: id, ConfigAuthority: configPath}
	binding := developmentBinding(o)
	o.startupAdmission = productionStartupAdmission{paths: productionAuthorityPaths{config: configPath, conversations: id.Store},
		generationPreflight: true, bounded: &binding}

	startOrdinaryGenerationFixtureWithPolicy(t, o, auth, true, nil, func(srv *server.Server, _ developmentHostOptions, endpoint string, _ func()) {
		srv.SetOpenLLMProvider(&restartScript{newChatScript: script, restarted: restarted, log: filepath.Join(root, "calls-"+host)})
		owner, err := srv.Retain(context.Background(), chat)
		if err != nil {
			t.Fatal(err)
		}
		bound := metadata.NewIncomingContext(context.Background(), metadata.Pairs("cercano-host-instance", owner.Host,
			"cercano-conversation-id", owner.Conversation, "cercano-ownership-epoch", owner.Epoch, "cercano-terminal-attachment", "setup"))
		if r, err := srv.SetPermissionMode(bound, &pb.SetPermissionModeRequest{Mode: string(agent.ModeStrict)}); err != nil || !r.GetOk() {
			t.Fatal(r, err)
		}
		// The shared fixture's watchdog panics on inference; supervision is not under test here.
		if _, err := srv.UpdateConfig(bound, &pb.UpdateConfigRequest{WatchdogEnabled: "false"}); err != nil {
			t.Fatal(err)
		}
		record := launchSelection{Identity: id, Endpoint: endpoint, TokenFile: base + ".token", ConfigAuthority: configPath, Generation: generation}
		if err := launchExclusive(base+".json", record); err != nil {
			t.Fatal(err)
		}
		if err := publishCurrentTarget(state, record); err != nil {
			t.Fatal(err)
		}
		record.Conversation, record.Epoch = owner.Conversation, owner.Epoch
		selection := filepath.Join(root, "session-"+host+".json")
		if err := launchExclusive(selection, record); err != nil {
			t.Fatal(err)
		}
		ready(map[string]string{"selection": selection})
	})
}

// restartScript logs every model call by chat. The first host follows the shared
// script; the restarted one only ever answers with text, naming the chat it saw.
type restartScript struct {
	*newChatScript
	restarted bool
	log       string
}

func (p *restartScript) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	kind, last := "original", ""
	for _, m := range req.Messages {
		for _, b := range m.Blocks {
			if strings.HasPrefix(b.Text, "<host:execute-approved-plan/>") {
				kind = "run"
			}
			if m.Role == llm.RoleUser && b.Text != "" {
				last = b.Text
			}
		}
	}
	p.mu.Lock()
	f, err := os.OpenFile(p.log, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err == nil {
		_, err = fmt.Fprintf(f, "%s: %q\n", kind, last)
		_ = f.Close()
	}
	p.mu.Unlock()
	if err != nil {
		return nil, err
	}
	if !p.restarted {
		return p.newChatScript.StreamChat(ctx, req)
	}
	return &newChatReader{ctx: ctx, events: []llm.StreamEvent{{Type: llm.EventMessageStart},
		{Type: llm.EventTextDelta, TextDelta: "Answer in the " + kind + " chat."}, {Type: llm.EventMessageStop, StopReason: "end_turn"}}}, nil
}
