package agentclient

import (
	"context"

	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// Named projects. Every call targets the connected agent's own store; the
// agent attributes actions to its own actor. Generate one action ID per user
// action and reuse it when retrying after a lost response.

// ProjectsUnsupported reports whether err means the agent predates named
// projects. Callers should keep directory navigation and treat nothing as saved.
func ProjectsUnsupported(err error) bool { return status.Code(err) == codes.Unimplemented }

// ProjectOutcomeUnknown reports whether a mutation may or may not have been
// applied; retry with the same action ID to learn the stored result.
func ProjectOutcomeUnknown(err error) bool {
	switch status.Code(err) {
	case codes.Unavailable, codes.DeadlineExceeded, codes.Canceled:
		return true
	}
	return false
}

// ProjectRevisionConflict reports that projects changed elsewhere (or the
// labeled Undo is no longer newest): refresh the snapshot before retrying.
func ProjectRevisionConflict(err error) bool { return status.Code(err) == codes.Aborted }

// GetProjectSnapshot returns all projects (including empty ones) with counts,
// memberships, revision and the next labeled Undo.
func (c *Client) GetProjectSnapshot(ctx context.Context) (*proto.ProjectSnapshot, error) {
	return c.readAgent().GetProjectSnapshot(ctx, &proto.GetProjectSnapshotRequest{})
}

// MutateProjects applies one project action (create, rename, default
// directory, delete, move/unfile or approved batch).
func (c *Client) MutateProjects(ctx context.Context, req *proto.ProjectMutationRequest) (*proto.ProjectMutationResponse, error) {
	return c.readAgent().MutateProjects(ctx, req)
}

// CreateProject is a convenience for MutateProjects with a create change.
func (c *Client) CreateProject(ctx context.Context, actionID string, expectedRevision int64, name, defaultDir string) (*proto.ProjectMutationResponse, error) {
	return c.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: actionID, ExpectedRevision: expectedRevision,
		Change: &proto.ProjectMutationRequest_Create{Create: &proto.ProjectCreate{Name: name, DefaultDir: defaultDir}}})
}

// MoveConversationToProject files a chat in projectID; empty projectID unfiles it.
func (c *Client) MoveConversationToProject(ctx context.Context, actionID string, expectedRevision int64, conversationID, projectID string) (*proto.ProjectMutationResponse, error) {
	return c.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: actionID, ExpectedRevision: expectedRevision,
		Change: &proto.ProjectMutationRequest_Move{Move: &proto.ProjectMove{ConversationId: conversationID, ProjectId: projectID}}})
}

// UndoProjectAction reverses targetActionID, which must be the snapshot's
// next_undo. A refused (unsafe) Undo returns UndoConflictReasons and no error.
func (c *Client) UndoProjectAction(ctx context.Context, actionID, targetActionID string) (*proto.ProjectMutationResponse, error) {
	return c.readAgent().UndoProjectAction(ctx, &proto.UndoProjectActionRequest{ActionId: actionID, TargetActionId: targetActionID})
}

// CreateProjectChat creates an empty ordinary chat filed in a project. workDir
// overrides the project's default directory; the response holds the validated
// directory to use for the chat's turns.
func (c *Client) CreateProjectChat(ctx context.Context, req *proto.CreateProjectChatRequest) (*proto.CreateProjectChatResponse, error) {
	return c.readAgent().CreateProjectChat(ctx, req)
}
