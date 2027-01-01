package server

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"log"
	"path/filepath"
	"sync"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	runnersvc "cercano/source/server/internal/runner"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	protobuf "google.golang.org/protobuf/proto"
)

// newChatRuns owns live offers and the chats started from them. Its context is
// independent of every client stream and of the conversation that approved the
// plan, so neither can stop a started chat. The zero value is ready to use.
type newChatRuns struct {
	mu     sync.Mutex
	plans  map[string]*newChatPlan // by input request ID
	owned  map[broker.Owner]bool   // running chats on a chat-bound host
	asking map[broker.Owner]int    // delegated helpers waiting for an answer, by execution chat
	active int                     // accepted chats still being set up or running
	closed bool
	ctx    context.Context
	cancel context.CancelFunc
	wg     sync.WaitGroup
}

// publish makes a plan acceptable until the returned func runs.
func (r *newChatRuns) publish(requestID string, p *newChatPlan) func() {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.plans == nil {
		r.plans = make(map[string]*newChatPlan)
	}
	r.plans[requestID] = p
	return func() {
		r.mu.Lock()
		defer r.mu.Unlock()
		delete(r.plans, requestID)
	}
}

func (r *newChatRuns) plan(requestID string) *newChatPlan {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.plans[requestID]
}

func (r *newChatRuns) begin() (context.Context, bool) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		return nil, false
	}
	if r.ctx == nil {
		r.ctx, r.cancel = context.WithCancel(context.Background())
	}
	r.wg.Add(1)
	r.active++
	return r.ctx, true
}

func (r *newChatRuns) end() {
	r.mu.Lock()
	r.active--
	r.mu.Unlock()
	r.wg.Done()
}

func (r *newChatRuns) busy() bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.active != 0
}

// wait counts helpers waiting for an answer in an execution chat.
func (r *newChatRuns) wait(o broker.Owner, change int) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.asking == nil {
		r.asking = make(map[broker.Owner]int)
	}
	if r.asking[o] += change; r.asking[o] == 0 {
		delete(r.asking, o)
	}
}

// running reports whether a chat started from an offer is still executing or
// has a helper waiting for an answer.
func (r *newChatRuns) running(o broker.Owner) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.owned[o] || r.asking[o] != 0
}

func (r *newChatRuns) setRunning(o broker.Owner, on bool) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.owned == nil {
		r.owned = make(map[broker.Owner]bool)
	}
	if on {
		r.owned[o] = true
	} else {
		delete(r.owned, o)
	}
}

// close stops admitting and cancels running chats; wait on wg to join them.
func (r *newChatRuns) close() {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.closed = true
	if r.cancel != nil {
		r.cancel()
	}
}

// ExecuteInNewChat accepts a live PermissionRequired.new_chat_offer. The
// prompt is consumed before any setup, so a repeat can never start a second
// chat, and the original tool call never executes.
func (s *Server) ExecuteInNewChat(ctx context.Context, req *proto.ExecuteInNewChatRequest) (*proto.ExecuteInNewChatResponse, error) {
	if req == nil || !validPromptID(req.ConversationId) || !validPromptID(req.ToolUseId) || !validPromptID(req.InputRequestId) ||
		req.Destination == proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_UNSPECIFIED {
		return nil, status.Error(codes.InvalidArgument, "conversation_id, tool_use_id, input_request_id and destination are required")
	}
	stale := status.Error(codes.FailedPrecondition, "this new chat offer is no longer available")
	plan := s.newChats.plan(req.InputRequestId)
	// Also covers clients that kept an offer from an older agent: without exact
	// chat ownership, nobody could securely answer the new chat after reconnecting.
	if !s.canStartNewChats() || plan == nil || plan.source != req.ConversationId || plan.offer.Destination != req.Destination {
		return nil, stale
	}
	if s.workFenced.Load() {
		return nil, status.Error(codes.Unavailable, "agent is shutting down")
	}
	runCtx, ok := s.newChats.begin()
	if !ok {
		return nil, status.Error(codes.Unavailable, "agent is shutting down")
	}
	finish := s.newChats.end
	started := false
	defer func() {
		if !started {
			finish()
		}
	}()
	// The chat outlives this RPC, so it needs its own policy admission.
	if s.backgroundWorkAdmission != nil {
		scoped, release, err := s.backgroundWorkAdmission(runCtx)
		if err != nil {
			log.Printf("[new-chat] admission for %s: %v", plan.source, err)
			return nil, status.Error(codes.FailedPrecondition, "a new chat cannot be started right now")
		}
		runCtx = scoped
		finish = func() { release(); s.newChats.end() }
	}
	if err := ctx.Err(); err != nil {
		return nil, status.FromContextError(err).Err()
	}
	setupCtx, deliver, settle, err := s.claimNewChatPrompt(ctx, runCtx, req)
	if err != nil {
		return nil, err
	}
	if deliver == nil {
		return nil, stale
	}
	defer settle()
	fail := func(reason, retained string) *proto.ExecuteInNewChatResponse {
		msg := "The user chose to execute this plan in a new chat, but it could not be started: " + reason + " Nothing is executing. Do not start the plan here unless the user asks."
		if retained != "" {
			msg += " Folder kept: " + retained
		}
		deliver(agent.Decision{Message: msg})
		return &proto.ExecuteInNewChatResponse{Error: reason, RetainedPath: retained}
	}
	// Never leave the original turn waiting, even after a panic.
	defer fail("setup stopped unexpectedly.", "")

	child, reason, retained := s.createNewChat(setupCtx, plan)
	if reason != "" {
		return fail(reason, retained), nil
	}
	childCtx, finishWork, err := s.beginNewChatWork(runCtx, child)
	if err != nil {
		log.Printf("[new-chat] admit %s: %v", child, err)
		return fail("the agent could not start work in the new chat.", s.discardNewChat(plan, child)), nil
	}
	turnCtx, gen, release, acquired := s.turnBroker.TryBeginTurn(s.accountingContext(childCtx, "main", child), child)
	if !acquired {
		finishWork(context.Canceled)
		return fail("the agent is shutting down.", s.discardNewChat(plan, child)), nil
	}
	started = true
	go func() {
		defer finish()
		err := errors.New("new chat run stopped unexpectedly")
		defer func() { finishWork(err) }()
		err = s.runNewChat(turnCtx, plan, child, gen, release)
	}()
	deliver(agent.Decision{Handled: true, Message: fmt.Sprintf(
		"The user chose to execute this plan in a new chat instead. It is already running there: %q (conversation %s), in %s. Do not execute the plan in this conversation.",
		plan.offer.Title, child, plan.offer.WorkDir)})
	return &proto.ExecuteInNewChatResponse{Ok: true, NewConversationId: child,
		Destination: protobuf.Clone(plan.offer).(*proto.ExecuteInNewChatOffer)}, nil
}

// createNewChat prepares exactly the offered destination, then stores the
// chat. A non-empty reason is safe to show and means no chat exists.
func (s *Server) createNewChat(ctx context.Context, p *newChatPlan) (child, reason, retained string) {
	if p.repo != nil {
		kept, err := p.repo.CreateManagedWorktree(ctx, p.worktree)
		if err != nil {
			log.Printf("[new-chat] worktree for %s: %v", p.source, err)
			return "", "the new worktree could not be created.", kept
		}
	} else if err := p.checkSharedFolder(ctx); err != nil {
		log.Printf("[new-chat] shared folder for %s: %v", p.source, err)
		return "", "the project folder or plan changed after the offer.", ""
	}
	child = conversation.NewID()
	store, ok := s.persistSvc.Store().(executionChatStore)
	err := errors.New("store cannot create execution chats")
	create := func(ctx context.Context) error {
		return store.CreateExecutionChat(ctx, conversation.ExecutionChat{ID: child, SourceID: p.source,
			Title: p.offer.Title, ProjectDir: p.project, WorkDir: p.offer.WorkDir, Run: p.run})
	}
	if ok {
		err = s.createOwnedNewChat(ctx, p.source, child, create)
	}
	if err != nil {
		log.Printf("[new-chat] store chat for %s: %v", p.source, err)
		return "", "the new chat could not be saved.", s.discardNewChat(p, child)
	}
	return child, "", ""
}

// discardNewChat undoes setup for a chat that never ran. The folder is removed
// only once the chat is proven absent, since a failed commit may have landed.
func (s *Server) discardNewChat(p *newChatPlan, child string) (retained string) {
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	store := s.persistSvc.Store()
	s.discardOwnedNewChat(ctx, child)
	if p.repo == nil {
		return ""
	}
	if _, err := store.Get(ctx, child); !errors.Is(err, sql.ErrNoRows) {
		return p.worktree.Root
	}
	return p.repo.RemoveManagedWorktree(ctx, p.worktree)
}

// runNewChat drives the chat's first turn and its autonomous continuation
// through the ordinary turn path, with the ordinary permission gates.
func (s *Server) runNewChat(ctx context.Context, p *newChatPlan, child string, gen uint64, release func()) error {
	stream := &completionTurnStream{ctx: ctx, server: s, parent: child, generation: gen}
	err := s.streamConversationTurn(&proto.ProcessRequestRequest{
		ConversationId: child, Input: p.kickoff(), WorkDir: p.offer.WorkDir, DebugMode: true,
	}, stream, &completionTurnLease{ctx: ctx, gen: gen, release: release, resumeAutonomy: true})
	if err != nil {
		log.Printf("[new-chat] turn %s: %v", child, err)
	}
	if err != nil || !stream.succeeded {
		s.turnBroker.Publish(child, gen, runnersvc.Event{Kind: runnersvc.EventDone, Result: runnersvc.Result{
			Notice: "Execution stopped before finishing. Send a message to continue."}})
	}
	release()
	// Results that arrived while this turn held the conversation.
	if w, _ := ctx.Value(ownedCompletionKey{}).(*ownedCompletionWake); w == nil {
		s.notifyTaskChange(child)
	} else if notifyErr := s.notifyOwnedTaskChange(context.WithoutCancel(ctx), w.owner, child); notifyErr != nil {
		log.Printf("[new-chat] task results %s: %v", child, notifyErr)
	}
	return err
}

func (p *newChatPlan) kickoff() string {
	root, where := p.project, "This folder is not a Git project and is shared with the chat that approved the plan."
	if p.repo != nil {
		root = p.worktree.Root
		where = fmt.Sprintf("This is a new linked worktree on branch %s, created at the approved commit %s. Do all work here, not in the original checkout.", p.offer.Branch, p.offer.Commit)
	}
	return fmt.Sprintf(executionKickoff+"\nThe user approved this plan in another chat and chose to execute it here. That chat's history and tool permissions were not carried over.\n\nSpec: %s\nPlan: %s\nWorking directory: %s\n%s\n\nApproved run brief (JSON):\n%s\n\nRead the spec and the plan, then carry out the plan under the brief. Autonomous mode is already active; call request_autonomous_exit when the brief is satisfied.",
		filepath.Join(root, filepath.FromSlash(p.offer.SpecPath)), filepath.Join(root, filepath.FromSlash(p.offer.PlanPath)), p.offer.WorkDir, where, p.run.BriefJSON)
}

// hostTurnDir is the folder for a turn the host starts by itself. A chat's
// development folder can differ from the project it is filed under.
func hostTurnDir(info conversation.Info) string {
	if info.DevWorkDir != "" {
		return info.DevWorkDir
	}
	return info.ProjectDir
}
