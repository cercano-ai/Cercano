package server

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"sort"
	"strings"

	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// projectActor is the single server-derived actor for project actions. The
// spec asks for one shared chronological Undo history, so every client of
// this agent acts as the same actor. Clients cannot supply or select it.
const projectActor = "cercano-agent"

// projectStore returns the agent's own authorized conversation store as a
// project store. Clients never select a store or path.
func (s *Server) projectStore() (conversation.ProjectStore, error) {
	if s.resumePersistenceUnavailable() {
		return nil, resumePersistenceUnavailableError()
	}
	ps, ok := s.persistSvc.Store().(conversation.ProjectStore)
	if !ok {
		return nil, status.Error(codes.FailedPrecondition, "named projects are not supported by this conversation store")
	}
	return ps, nil
}

// beginProjectWrite admits a project mutation through the existing ordinary
// service admission, unchanged: no coexistence host -> admitted; unintegrated
// coexistence host -> refused; ordinary generation -> a single-chat move is
// admitted against that chat's exact owner, and shared actions require the
// exact terminal binding (as shared settings do). The store's ownership fence
// additionally refuses membership changes without a live capability.
func (s *Server) beginProjectWrite(ctx context.Context, conversationID string) (context.Context, *foregroundWork, error) {
	if s.coexistence == nil {
		return ctx, nil, nil
	}
	return s.beginOrdinaryServiceWork(ctx, conversationID)
}

// GetProjectSnapshot implements proto.AgentServer.
func (s *Server) GetProjectSnapshot(ctx context.Context, _ *proto.GetProjectSnapshotRequest) (*proto.ProjectSnapshot, error) {
	ps, err := s.projectStore()
	if err != nil {
		return nil, err
	}
	snap, err := ps.ProjectSnapshot(ctx, projectActor)
	if err != nil {
		return nil, projectStatus(err, conversation.OutcomeNotEntered)
	}
	return projectSnapshotProto(snap), nil
}

// MutateProjects implements proto.AgentServer.
func (s *Server) MutateProjects(ctx context.Context, req *proto.ProjectMutationRequest) (*proto.ProjectMutationResponse, error) {
	ps, err := s.projectStore()
	if err != nil {
		return nil, err
	}
	if req == nil || req.GetChange() == nil {
		return nil, status.Error(codes.InvalidArgument, "a project change is required")
	}
	target := ""
	if mv := req.GetMove(); mv != nil {
		target = mv.GetConversationId()
	}
	ctx, work, err := s.beginProjectWrite(ctx, target)
	if err != nil {
		return nil, err
	}
	defer work.finish()
	r := conversation.ProjectRequest{Actor: projectActor, ActionID: req.GetActionId(), ExpectedRevision: req.GetExpectedRevision()}
	var res conversation.ProjectActionResult
	var sr conversation.StorageResult
	switch c := req.GetChange().(type) {
	case *proto.ProjectMutationRequest_Create:
		res, sr = ps.CreateProject(ctx, r, c.Create.GetName(), c.Create.GetDefaultDir())
	case *proto.ProjectMutationRequest_Rename:
		res, sr = ps.RenameProject(ctx, r, c.Rename.GetProjectId(), c.Rename.GetName())
	case *proto.ProjectMutationRequest_SetDefaultDir:
		res, sr = ps.SetProjectDefaultDir(ctx, r, c.SetDefaultDir.GetProjectId(), c.SetDefaultDir.GetDefaultDir())
	case *proto.ProjectMutationRequest_Delete:
		res, sr = ps.DeleteProject(ctx, r, c.Delete.GetProjectId())
	case *proto.ProjectMutationRequest_Move:
		if c.Move.GetNewProjectKey() != "" {
			return nil, status.Error(codes.InvalidArgument, "new_project_key is valid only in a batch")
		}
		res, sr = ps.MoveConversation(ctx, r, c.Move.GetConversationId(), c.Move.GetProjectId())
	case *proto.ProjectMutationRequest_Batch:
		res, sr = ps.ApplyProjectBatch(ctx, r, projectBatchFromProto(c.Batch))
	default:
		return nil, status.Error(codes.InvalidArgument, "unsupported project change")
	}
	if sr.Err != nil {
		if work != nil {
			persistsvc.ReportWriteFailure(ctx, sr.Err)
		}
		return nil, projectStatus(sr.Err, sr.Evidence())
	}
	if err := work.check(); err != nil {
		return nil, err
	}
	return &proto.ProjectMutationResponse{Result: projectResultProto(res), Snapshot: s.projectSnapshotAfter(ctx, ps)}, nil
}

// UndoProjectAction implements proto.AgentServer. A conflict that makes the
// reversal unsafe is a normal response with reasons; nothing changed and
// the action stays undoable.
func (s *Server) UndoProjectAction(ctx context.Context, req *proto.UndoProjectActionRequest) (*proto.ProjectMutationResponse, error) {
	ps, err := s.projectStore()
	if err != nil {
		return nil, err
	}
	ctx, work, err := s.beginProjectWrite(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	res, sr := ps.UndoProjectAction(ctx, projectActor, req.GetActionId(), req.GetTargetActionId())
	var conflict *conversation.ProjectUndoConflict
	if errors.As(sr.Err, &conflict) {
		return &proto.ProjectMutationResponse{UndoConflictReasons: append([]string(nil), conflict.Reasons...), Snapshot: s.projectSnapshotAfter(ctx, ps)}, nil
	}
	if sr.Err != nil {
		return nil, projectStatus(sr.Err, sr.Evidence())
	}
	return &proto.ProjectMutationResponse{Result: projectResultProto(res), Snapshot: s.projectSnapshotAfter(ctx, ps)}, nil
}

// CreateProjectChat implements proto.AgentServer. It creates an ordinary
// conversation row with a validated directory and files it in the project as
// one Undo step. It is unrelated to ExecuteInNewChat: no plan, run or worktree is involved. The
// client then sends turns to conversation_id with the returned work_dir.
func (s *Server) CreateProjectChat(ctx context.Context, req *proto.CreateProjectChatRequest) (*proto.CreateProjectChatResponse, error) {
	ps, err := s.projectStore()
	if err != nil {
		return nil, err
	}
	// A coexistence host binds every conversation to the terminal that owns
	// it; a chat created here has none, so refuse (as ExecuteInNewChat does).
	if s.coexistence != nil {
		return nil, status.Error(codes.FailedPrecondition, "new project chats are not available on a coexistence host")
	}
	if s.workFenced.Load() {
		return nil, status.Error(codes.Unavailable, "agent is shutting down")
	}
	convID := req.GetConversationId()
	if !validPromptID(convID) || strings.TrimSpace(convID) != convID || len(convID) > 128 {
		return nil, status.Error(codes.InvalidArgument, "a client-generated conversation_id is required")
	}
	if req.GetProjectId() == "" {
		return nil, status.Error(codes.InvalidArgument, "project_id is required")
	}
	// The project lookup, default-directory choice, existence check, chat row,
	// filing and action record are one store transaction: a failure leaves
	// nothing behind (no cleanup delete), an existing chat is never attached,
	// and a retry with the same action_id replays the stored result.
	requested := req.GetWorkDir()
	r := conversation.ProjectRequest{Actor: projectActor, ActionID: req.GetActionId(), ExpectedRevision: req.GetExpectedRevision()}
	res, sr := ps.CreateProjectConversation(ctx, r, convID, req.GetProjectId(), requested, func(defaultDir string) (string, error) {
		if requested != "" {
			return validateNewChatDir(requested)
		}
		return validateNewChatDir(defaultDir)
	})
	if sr.Err != nil {
		return nil, projectStatus(sr.Err, sr.Evidence())
	}
	if res.ConversationID != convID || res.WorkDir == "" {
		return nil, status.Error(codes.AlreadyExists, conversation.ErrProjectActionReused.Error())
	}
	workDir := res.WorkDir
	return &proto.CreateProjectChatResponse{ConversationId: convID, WorkDir: workDir, Result: projectResultProto(res), Snapshot: s.projectSnapshotAfter(ctx, ps)}, nil
}

// validateNewChatDir requires an existing absolute directory and never
// substitutes another path.
func validateNewChatDir(dir string) (string, error) {
	if dir == "" {
		return "", status.Error(codes.InvalidArgument, "a working directory is required (the project has no default directory)")
	}
	if strings.ContainsRune(dir, 0) || !filepath.IsAbs(dir) || len(dir) > 4096 {
		return "", status.Error(codes.InvalidArgument, "the working directory must be an absolute path")
	}
	dir = filepath.Clean(dir)
	fi, err := os.Stat(dir)
	if err != nil || !fi.IsDir() {
		return "", status.Error(codes.FailedPrecondition, "the working directory does not exist or is not a folder")
	}
	return dir, nil
}

func (s *Server) projectSnapshotAfter(ctx context.Context, ps conversation.ProjectStore) *proto.ProjectSnapshot {
	snap, err := ps.ProjectSnapshot(context.WithoutCancel(ctx), projectActor)
	if err != nil {
		return nil
	}
	return projectSnapshotProto(snap)
}

// projectStatus maps store errors to stable codes. An unknown outcome is
// reported as UNAVAILABLE: retry with the same action_id to learn the result.
func projectStatus(err error, evidence conversation.MutationEvidence) error {
	if _, ok := status.FromError(err); ok && status.Code(err) != codes.Unknown {
		return err
	}
	switch {
	case errors.Is(err, context.Canceled), errors.Is(err, context.DeadlineExceeded):
		if evidence == conversation.OutcomeUnknown {
			return status.Error(codes.Unavailable, "project change outcome unknown; retry with the same action_id")
		}
		return status.FromContextError(err).Err()
	case errors.Is(err, conversation.ErrProjectInvalid):
		return status.Error(codes.InvalidArgument, err.Error())
	case errors.Is(err, conversation.ErrProjectNotFound), errors.Is(err, conversation.ErrProjectConversationNotFound):
		return status.Error(codes.NotFound, err.Error())
	case errors.Is(err, conversation.ErrProjectActionReused), errors.Is(err, conversation.ErrProjectConversationExists):
		return status.Error(codes.AlreadyExists, err.Error())
	case errors.Is(err, conversation.ErrProjectRevisionConflict):
		return status.Error(codes.Aborted, "projects changed elsewhere; refresh and try again")
	case errors.Is(err, conversation.ErrProjectUndoStale):
		return status.Error(codes.Aborted, err.Error()+"; refresh the Undo label")
	case errors.Is(err, conversation.ErrProjectNothingToUndo):
		return status.Error(codes.FailedPrecondition, err.Error())
	}
	if evidence == conversation.OutcomeUnknown {
		return status.Error(codes.Unavailable, "project change outcome unknown; retry with the same action_id")
	}
	return status.Errorf(codes.FailedPrecondition, "project change refused: %v", err)
}

func projectSnapshotProto(s conversation.ProjectSnapshot) *proto.ProjectSnapshot {
	out := &proto.ProjectSnapshot{Revision: s.Revision}
	for _, p := range s.Projects {
		out.Projects = append(out.Projects, &proto.ProjectSummary{Id: p.ID, Name: p.Name, DefaultDir: p.DefaultDir, MemberCount: int32(p.Members)})
	}
	for c, p := range s.Memberships {
		out.Memberships = append(out.Memberships, &proto.ProjectMembership{ConversationId: c, ProjectId: p})
	}
	// Deterministic order for clients and tests.
	sortMemberships(out.Memberships)
	if u := s.NextUndo; u != nil {
		out.NextUndo = &proto.ProjectUndoStep{ActionId: u.ActionID, Kind: u.Kind, Label: u.Label, Seq: u.Seq}
	}
	return out
}

func sortMemberships(m []*proto.ProjectMembership) {
	sort.Slice(m, func(i, j int) bool { return m[i].ConversationId < m[j].ConversationId })
}

func projectResultProto(r conversation.ProjectActionResult) *proto.ProjectActionResult {
	return &proto.ProjectActionResult{
		ActionId: r.ActionID, Kind: r.Kind, Label: r.Label, Seq: r.Seq, Revision: r.Revision,
		NoOp: r.NoOp, Replayed: r.Replayed, ProjectId: r.ProjectID, CreatedProjects: r.CreatedProjects,
		UndoneActionId: r.UndoneActionID, RetainedProjects: r.RetainedProjects,
	}
}

func projectBatchFromProto(b *proto.ProjectBatch) conversation.ProjectBatch {
	var out conversation.ProjectBatch
	for _, np := range b.GetNewProjects() {
		out.NewProjects = append(out.NewProjects, conversation.NewProject{Key: np.GetKey(), Name: np.GetName(), DefaultDir: np.GetDefaultDir()})
	}
	for _, mv := range b.GetMoves() {
		out.Moves = append(out.Moves, conversation.ProjectMove{ConversationID: mv.GetConversationId(), ProjectID: mv.GetProjectId(), NewProjectKey: mv.GetNewProjectKey()})
	}
	return out
}
