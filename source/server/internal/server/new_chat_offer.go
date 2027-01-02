package server

import (
	"context"
	"encoding/json"
	"errors"
	"log"
	"path"
	"path/filepath"
	"regexp"
	"strings"
	"time"

	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/gitflow"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
)

// newChatOfferTimeout bounds how long looking for a destination may delay an
// approval prompt. On expiry the prompt simply appears without the offer.
const newChatOfferTimeout = 10 * time.Second

type executionChatStore interface {
	CreateExecutionChat(context.Context, conversation.ExecutionChat) error
}

// newChatPlan is one offered destination plus everything needed to honor it
// exactly. It is immutable once published.
type newChatPlan struct {
	source   string // conversation holding the approval
	offer    *proto.ExecuteInNewChatOffer
	approved builtins.ApprovedPlan
	run      conversation.AutonomyRun
	root     string                  // folder the source turn works in; the chat is filed here
	project  string                  // approved project root, resolved under root without symlinks
	repo     *gitflow.Repo           // managed worktree only
	worktree gitflow.ManagedWorktree // managed worktree only
}

// canStartNewChats limits runs in their own chat to hosts where the exact owner
// can reconnect and answer. A lifecycle-only or prepared host cannot own one.
func (s *Server) canStartNewChats() bool { return s.coexistence != nil && s.ordinaryGeneration }

// offerNewChat returns the destination for running the approved plan in its
// own chat, or nil when that cannot be offered with certainty. It creates
// nothing, and any doubt or error withholds the offer.
func (s *Server) offerNewChat(ctx context.Context, conv, tool string, args json.RawMessage, workDir string) *newChatPlan {
	if tool != "request_autonomous_execution" || !s.canStartNewChats() || s.workFenced.Load() ||
		!filepath.IsAbs(workDir) || s.persistSvc == nil || s.persistSvc.Store() == nil {
		return nil
	}
	if _, ok := s.persistSvc.Store().(executionChatStore); !ok {
		return nil
	}
	ctx, cancel := context.WithTimeout(ctx, newChatOfferTimeout)
	defer cancel()
	p, err := planNewChat(ctx, s.persistSvc.Store(), conv, args, filepath.Clean(workDir))
	if err != nil {
		log.Printf("[new-chat] not offered for %s: %v", conv, err)
		return nil
	}
	return p
}

func planNewChat(ctx context.Context, store conversation.Store, conv string, args json.RawMessage, workDir string) (*newChatPlan, error) {
	info, err := store.Get(ctx, conv)
	if err != nil {
		return nil, err
	}
	if info.Kind == "subagent" {
		return nil, errors.New("sub-agent conversation")
	}
	turns, err := store.GetTurns(ctx, conv)
	if err != nil {
		return nil, err
	}
	approved, ok := latestApprovedPlan(turns)
	if !ok {
		return nil, errors.New("no recorded plan approval")
	}
	run, err := approved.ExecutionRun(args)
	if err != nil {
		return nil, err
	}
	slug := effortSlug(approved.EffortDir)
	if slug == "" {
		return nil, errors.New("effort has no usable name")
	}
	// The recorded root is re-resolved exactly; a root that is now missing, a
	// symlink, or outside the folder withholds the offer.
	project, err := builtins.ResolveProjectRoot(workDir, approved.ProjectRoot)
	if err != nil {
		return nil, err
	}
	p := &newChatPlan{source: conv, approved: approved, run: run, root: workDir, project: project, offer: &proto.ExecuteInNewChatOffer{
		Title: effortTitle(slug), PlanPath: approved.PlanPath, SpecPath: approved.SpecPath,
	}}
	if approved.Commit == "" {
		if err := p.checkSharedFolder(ctx); err != nil {
			return nil, err
		}
		p.offer.Destination = proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_SHARED_FOLDER
		p.offer.WorkDir = project
		return p, nil
	}

	here, err := gitflow.Open(project)
	if err != nil {
		return nil, err
	}
	prefix, err := here.WorktreePrefix(ctx)
	if err != nil {
		return nil, err
	}
	if p.repo, err = here.AtWorktreeRoot(ctx); err != nil {
		return nil, err
	}
	same, err := p.repo.FilesMatchCommit(ctx, approved.Commit, []string{approved.SpecPath, approved.PlanPath})
	if err != nil {
		return nil, err
	}
	if !same {
		return nil, errors.New("plan files changed since approval")
	}
	if prefix != "" && !p.repo.IsDirAt(ctx, approved.Commit, prefix) {
		return nil, errors.New("working folder is not in the approved commit")
	}
	if p.worktree, err = p.repo.PlanManagedWorktree(ctx, approved.Commit, slug); err != nil {
		return nil, err
	}
	clean, err := p.repo.Clean(ctx)
	if err != nil {
		return nil, err
	}
	p.offer.Destination = proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_MANAGED_WORKTREE
	p.offer.WorkDir = filepath.Join(p.worktree.Root, filepath.FromSlash(prefix))
	p.offer.Branch = p.worktree.Branch
	p.offer.Commit = approved.Commit
	p.offer.SourceHasUncommittedChanges = !clean
	return p, nil
}

// checkSharedFolder proves the approved project root still resolves to the
// same real folder, still has no Git repository, and the plan files are still
// the approved ones.
func (p *newChatPlan) checkSharedFolder(ctx context.Context) error {
	if p.root != "" {
		project, err := builtins.ResolveProjectRoot(p.root, p.approved.ProjectRoot)
		if err != nil {
			return err
		}
		if project != p.project {
			return errors.New("project root changed since the offer")
		}
	}
	inGit, err := gitflow.InGitProject(ctx, p.project)
	if err != nil {
		return err
	}
	if inGit {
		return errors.New("plan was approved without a Git commit in a Git project")
	}
	digest, err := builtins.PlanDigest(p.project, p.approved.SpecPath, p.approved.PlanPath)
	if err != nil {
		return err
	}
	if digest != p.approved.Digest {
		return errors.New("plan files changed since approval")
	}
	return nil
}

// latestApprovedPlan finds the newest successful request_plan_approval in the
// durable history. Only the host writes tool results, so neither model prose
// nor a pasted message can stand in for an approval.
func latestApprovedPlan(turns []conversation.Turn) (builtins.ApprovedPlan, bool) {
	var latest builtins.ApprovedPlan
	found := false
	calls := map[string]llm.Block{} // IDs can repeat; the latest call owns one
	for _, t := range turns {
		var blocks []llm.Block
		if t.BlocksJSON == "" || json.Unmarshal([]byte(t.BlocksJSON), &blocks) != nil {
			continue
		}
		for _, b := range blocks {
			switch {
			case b.Type == llm.BlockToolUse && t.Role == string(llm.RoleAssistant):
				calls[b.ToolUseID] = b
			case b.Type == llm.BlockToolResult:
				call := calls[b.ToolUseRef]
				delete(calls, b.ToolUseRef)
				if call.ToolName != "request_plan_approval" || b.IsError {
					continue
				}
				// A newer approval replaces an older one even when its
				// record is unusable.
				latest, found = builtins.ParseApprovedPlan(call.ToolInput, b.Content)
			}
		}
	}
	return latest, found
}

var slugSeparators = regexp.MustCompile(`[^a-z0-9]+`)

// effortSlug reduces an effort folder to characters safe in both a branch and
// a folder name.
func effortSlug(dir string) string {
	slug := strings.Trim(slugSeparators.ReplaceAllString(strings.ToLower(path.Base(dir)), "-"), "-")
	if len(slug) > 48 {
		slug = strings.TrimRight(slug[:48], "-")
	}
	return slug
}

func effortTitle(slug string) string {
	title := strings.ReplaceAll(slug, "-", " ")
	return strings.ToUpper(title[:1]) + title[1:]
}
