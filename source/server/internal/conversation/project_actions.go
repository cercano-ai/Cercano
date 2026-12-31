package conversation

import (
	"context"
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
	"sort"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"
)

// Project actions are the only writers of project state. Every action runs in
// one beginProjectChange transaction that (1) advances the revision, (2)
// validates the request against the state at that revision, (3) applies the
// change and (4) records the action's identity, request digest, before/after
// images and result in project_actions. Either all of it commits or none does.
// Failed and no-op requests roll back, so they add no history step and leave
// the revision unchanged. Images hold only identifiers, project names and
// default directories: never prompts, recaps, titles or transcript content.

var (
	ErrProjectInvalid              = errors.New("invalid project request")
	ErrProjectNotFound             = errors.New("project not found")
	ErrProjectConversationNotFound = errors.New("conversation not found or not fileable")
	// ErrProjectConversationExists: a new project chat's ID already names a
	// conversation. Nothing was written and the existing chat is untouched.
	ErrProjectConversationExists = errors.New("conversation_id already names a different chat")
	// ErrProjectActionReused: the actor already used this action ID for a
	// different request. Nothing was written.
	ErrProjectActionReused  = errors.New("action id reused with a different request")
	ErrProjectNothingToUndo = errors.New("no project action to undo")
	// ErrProjectUndoStale: the caller's labeled Undo no longer names the next
	// undoable action. Nothing was written; refresh the label.
	ErrProjectUndoStale = errors.New("undo target is no longer the most recent action")
)

// ProjectUndoConflict explains why reversing an action is unsafe. The action
// stays undoable and no data changed.
type ProjectUndoConflict struct {
	ActionID string
	Reasons  []string
}

func (e *ProjectUndoConflict) Error() string {
	return "project undo conflict: " + strings.Join(e.Reasons, "; ")
}

const (
	maxProjectNameRunes = 120
	maxProjectDirBytes  = 4096
	maxActorBytes       = 256
	maxActionIDBytes    = 128
	maxBatchMoves       = 10000
	maxBatchProjects    = 500
	maxUndoAttempts     = 16
)

// ProjectRequest identifies one mutation. ActionID is scoped to Actor; a
// retry with the same actor, ID and request returns the stored result instead
// of applying again. ExpectedRevision must equal the current revision.
type ProjectRequest struct {
	Actor            string
	ActionID         string
	ExpectedRevision int64
}

// NewProject is a project created by a batch. Key is a request-local handle
// that moves reference; the store assigns the stable ID.
type NewProject struct {
	Key, Name, DefaultDir string
}

// ProjectMove files ConversationID into ProjectID (existing) or NewProjectKey
// (created by the same batch). Both empty moves it to Unfiled.
type ProjectMove struct {
	ConversationID, ProjectID, NewProjectKey string
}

// ProjectBatch is one approved set of creations and moves applied atomically
// as a single action (one Undo step).
type ProjectBatch struct {
	NewProjects []NewProject
	Moves       []ProjectMove
}

// ProjectActionResult is the durable outcome of an action; a replay returns
// the same values with Replayed set.
type ProjectActionResult struct {
	ActionID string
	Kind     string
	Label    string
	Seq      int64 // History position; 0 for a no-op.
	Revision int64 // Revision after the action (current revision for a no-op).
	NoOp     bool
	Replayed bool `json:"-"`
	// ProjectID is set for create, and for rename/edit/delete/move targets.
	ProjectID string `json:",omitempty"`
	// CreatedProjects maps batch keys to assigned project IDs.
	CreatedProjects map[string]string `json:",omitempty"`
	// Undo results: the reversed action and batch-created projects that were
	// kept because another writer renamed them or filed other chats in them.
	UndoneActionID   string   `json:",omitempty"`
	RetainedProjects []string `json:",omitempty"`
	// New project chat: the created conversation and its directory.
	ConversationID string `json:",omitempty"`
	WorkDir        string `json:",omitempty"`
}

// ProjectInfo is one project in a listing snapshot; empty projects included.
type ProjectInfo struct {
	ID, Name, DefaultDir string
	Members              int
}

// ProjectUndoLabel describes the action the next Undo would reverse.
type ProjectUndoLabel struct {
	ActionID string
	Kind     string
	Label    string
	Seq      int64
}

// ProjectSnapshot is a consistent read of projects, memberships, revision
// and the actor's next Undo, taken in one transaction.
type ProjectSnapshot struct {
	Revision    int64
	Projects    []ProjectInfo
	Memberships map[string]string // conversation ID -> project ID
	NextUndo    *ProjectUndoLabel
}

// ProjectStore is the project organization API. It is separate from Store so
// existing Store implementations are unaffected.
type ProjectStore interface {
	ProjectRevision(ctx context.Context) (int64, error)
	ProjectSnapshot(ctx context.Context, actor string) (ProjectSnapshot, error)
	CreateProject(ctx context.Context, req ProjectRequest, name, defaultDir string) (ProjectActionResult, StorageResult)
	RenameProject(ctx context.Context, req ProjectRequest, projectID, name string) (ProjectActionResult, StorageResult)
	SetProjectDefaultDir(ctx context.Context, req ProjectRequest, projectID, defaultDir string) (ProjectActionResult, StorageResult)
	DeleteProject(ctx context.Context, req ProjectRequest, projectID string) (ProjectActionResult, StorageResult)
	MoveConversation(ctx context.Context, req ProjectRequest, conversationID, projectID string) (ProjectActionResult, StorageResult)
	ApplyProjectBatch(ctx context.Context, req ProjectRequest, batch ProjectBatch) (ProjectActionResult, StorageResult)
	CreateProjectConversation(ctx context.Context, req ProjectRequest, conversationID, projectID, requestedDir string, resolveDir func(defaultDir string) (string, error)) (ProjectActionResult, StorageResult)
	UndoProjectAction(ctx context.Context, actor, actionID, targetActionID string) (ProjectActionResult, StorageResult)
}

var _ ProjectStore = (*sqliteStore)(nil)

// projectRow is a project's mutable state; nil in an image means absent.
type projectRow struct {
	Name, DefaultDir string
}

type projectImage struct {
	ID     string
	Before *projectRow `json:",omitempty"`
	After  *projectRow `json:",omitempty"`
}

// memberImage records one chat's membership; "" means Unfiled.
type memberImage struct {
	ConversationID string
	Before, After  string
}

type actionImages struct {
	Projects []projectImage `json:",omitempty"`
	Members  []memberImage  `json:",omitempty"`
}

func (im actionImages) empty() bool { return len(im.Projects) == 0 && len(im.Members) == 0 }

func (im actionImages) inverse() actionImages {
	out := actionImages{}
	for _, p := range im.Projects {
		out.Projects = append(out.Projects, projectImage{ID: p.ID, Before: p.After, After: p.Before})
	}
	for _, m := range im.Members {
		out.Members = append(out.Members, memberImage{ConversationID: m.ConversationID, Before: m.After, After: m.Before})
	}
	return out
}

// ---- validation ----

func invalid(format string, a ...any) error {
	return fmt.Errorf("%w: %s", ErrProjectInvalid, fmt.Sprintf(format, a...))
}

func validateIdentity(actor, actionID string) error {
	for name, v := range map[string]string{"actor": actor, "action id": actionID} {
		limit := maxActorBytes
		if name == "action id" {
			limit = maxActionIDBytes
		}
		if strings.TrimSpace(v) == "" || len(v) > limit || !utf8.ValidString(v) || strings.IndexFunc(v, unicode.IsControl) >= 0 {
			return invalid("%s must be 1-%d printable bytes", name, limit)
		}
	}
	return nil
}

func normalizeProjectName(name string) (string, error) {
	n := strings.TrimSpace(name)
	if n == "" || !utf8.ValidString(n) || utf8.RuneCountInString(n) > maxProjectNameRunes || strings.IndexFunc(n, unicode.IsControl) >= 0 {
		return "", invalid("project name must be 1-%d printable characters", maxProjectNameRunes)
	}
	return n, nil
}

// normalizeDefaultDir accepts "" (none) or a clean absolute path. Existence
// and access are checked by the client's existing directory validation.
func normalizeDefaultDir(dir string) (string, error) {
	d := strings.TrimSpace(dir)
	if d == "" {
		return "", nil
	}
	if len(d) > maxProjectDirBytes || !utf8.ValidString(d) || strings.ContainsRune(d, 0) || !filepath.IsAbs(d) {
		return "", invalid("default directory must be an absolute path")
	}
	return filepath.Clean(d), nil
}

func requestDigest(kind string, payload any) string {
	b, _ := json.Marshal(struct {
		Kind    string
		Payload any
	}{kind, payload})
	sum := sha256.Sum256(b)
	return hex.EncodeToString(sum[:])
}

// ---- transaction-local state reads ----

type queryer interface {
	QueryRowContext(context.Context, string, ...any) *sql.Row
	QueryContext(context.Context, string, ...any) (*sql.Rows, error)
}

func readProject(ctx context.Context, q queryer, id string) (*projectRow, error) {
	var r projectRow
	err := q.QueryRowContext(ctx, `SELECT name, default_dir FROM projects WHERE id=?`, id).Scan(&r.Name, &r.DefaultDir)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	return &r, nil
}

// readMembership returns the chat's project ("" for Unfiled) and whether the
// chat is an existing user-facing conversation.
func readMembership(ctx context.Context, q queryer, conversationID string) (string, bool, error) {
	var kind string
	err := q.QueryRowContext(ctx, `SELECT kind FROM conversations WHERE id=?`, conversationID).Scan(&kind)
	if errors.Is(err, sql.ErrNoRows) {
		return "", false, nil
	}
	if err != nil {
		return "", false, err
	}
	var project string
	err = q.QueryRowContext(ctx, `SELECT project_id FROM project_memberships WHERE conversation_id=?`, conversationID).Scan(&project)
	if errors.Is(err, sql.ErrNoRows) {
		err = nil
	}
	return project, kind == "main", err
}

func projectMembers(ctx context.Context, q queryer, projectID string) ([]string, error) {
	rows, err := q.QueryContext(ctx, `SELECT conversation_id FROM project_memberships WHERE project_id=? ORDER BY conversation_id`, projectID)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var out []string
	for rows.Next() {
		var id string
		if err := rows.Scan(&id); err != nil {
			return nil, err
		}
		out = append(out, id)
	}
	return out, rows.Err()
}

// applyImages moves the store from each image's Before to its After. Project
// rows are created/updated first, memberships next, and removed projects last
// so memberships never reference a missing project mid-transaction.
func applyImages(ctx context.Context, tx *sql.Tx, im actionImages) error {
	for _, p := range im.Projects {
		switch {
		case p.Before == nil && p.After != nil:
			if _, err := tx.ExecContext(ctx, `INSERT INTO projects(id,name,default_dir) VALUES(?,?,?)`, p.ID, p.After.Name, p.After.DefaultDir); err != nil {
				return err
			}
		case p.Before != nil && p.After != nil:
			if _, err := tx.ExecContext(ctx, `UPDATE projects SET name=?, default_dir=? WHERE id=?`, p.After.Name, p.After.DefaultDir, p.ID); err != nil {
				return err
			}
		}
	}
	for _, m := range im.Members {
		var err error
		if m.After == "" {
			_, err = tx.ExecContext(ctx, `DELETE FROM project_memberships WHERE conversation_id=?`, m.ConversationID)
		} else {
			_, err = tx.ExecContext(ctx, `INSERT INTO project_memberships(conversation_id,project_id) VALUES(?,?) ON CONFLICT(conversation_id) DO UPDATE SET project_id=excluded.project_id`, m.ConversationID, m.After)
		}
		if err != nil {
			return err
		}
	}
	for _, p := range im.Projects {
		if p.Before != nil && p.After == nil {
			if _, err := tx.ExecContext(ctx, `DELETE FROM projects WHERE id=?`, p.ID); err != nil {
				return err
			}
		}
	}
	return nil
}

// ---- action engine ----

// actionPlan is computed inside the transaction from state at the new
// revision. A plan with empty images is a no-op.
type actionPlan struct {
	label  string
	images actionImages
	result ProjectActionResult
	undoes int64 // for undo: seq of the reversed action
	// record forces a history step even when images are empty (an Undo that
	// consumes its action while keeping every retained project).
	record bool
}

type planFunc func(ctx context.Context, tx *sql.Tx) (actionPlan, error)

type storedAction struct {
	seq    int64
	digest string
	result ProjectActionResult
}

func lookupAction(ctx context.Context, q queryer, actor, actionID string) (*storedAction, error) {
	var a storedAction
	var resultJSON string
	err := q.QueryRowContext(ctx, `SELECT seq, request_digest, result_json FROM project_actions WHERE actor=? AND action_id=?`, actor, actionID).Scan(&a.seq, &a.digest, &resultJSON)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	if err := json.Unmarshal([]byte(resultJSON), &a.result); err != nil {
		return nil, err
	}
	a.result.Replayed = true
	return &a, nil
}

func replay(a *storedAction, digest string) (ProjectActionResult, StorageResult) {
	if a.digest != digest {
		return ProjectActionResult{}, notEntered(ErrProjectActionReused)
	}
	return a.result, NewStorageResult(OutcomeNoOp, nil)
}

// members reports the chats the action may change, for the coexistence
// capability check at admission. Fence triggers remain authoritative.
func (s *sqliteStore) runProjectAction(ctx context.Context, actor, actionID, kind, digest string, expected int64, members []string, plan planFunc) (ProjectActionResult, StorageResult) {
	if prior, err := lookupAction(ctx, s.db, actor, actionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	} else if prior != nil {
		return replay(prior, digest)
	}
	ch, err := s.beginProjectChange(ctx, expected, members...)
	if err != nil {
		if errors.Is(err, ErrProjectRevisionConflict) {
			// A concurrent identical request (lost response) may have won.
			if prior, lerr := lookupAction(ctx, s.db, actor, actionID); lerr == nil && prior != nil {
				return replay(prior, digest)
			}
		}
		return ProjectActionResult{}, notEntered(err)
	}
	tx := ch.Tx()
	if prior, err := lookupAction(ctx, tx, actor, actionID); err != nil || prior != nil {
		ch.rollback(ctx, err)
		if err != nil {
			return ProjectActionResult{}, notEntered(err)
		}
		return replay(prior, digest)
	}
	p, err := plan(ctx, tx)
	if err != nil {
		// Validation failures are proven rolled back; nothing was written.
		return ProjectActionResult{}, ch.rollback(ctx, err)
	}
	if p.images.empty() && !p.record {
		r := ch.rollback(ctx, nil)
		if r.Evidence() != OutcomeRolledBack {
			return ProjectActionResult{}, r
		}
		res := p.result
		res.ActionID, res.Kind, res.Label, res.NoOp, res.Revision = actionID, kind, p.label, true, expected
		return res, NewStorageResult(OutcomeNoOp, nil)
	}
	if err := applyImages(ctx, tx, p.images); err != nil {
		return ProjectActionResult{}, ch.rollback(ctx, mutationError(err))
	}
	res := p.result
	res.ActionID, res.Kind, res.Label, res.Revision = actionID, kind, p.label, ch.Revision()
	imagesJSON, _ := json.Marshal(p.images)
	// seq is assigned by the insert; record it in the stored result too.
	ins, err := tx.ExecContext(ctx, `INSERT INTO project_actions(actor,action_id,kind,request_digest,label,revision_before,revision_after,images_json,result_json,undoes,created_at) VALUES(?,?,?,?,?,?,?,?,'{}',?,?)`,
		actor, actionID, kind, digest, p.label, expected, ch.Revision(), string(imagesJSON), p.undoes, time.Now().UnixNano())
	if err != nil {
		return ProjectActionResult{}, ch.rollback(ctx, mutationError(err))
	}
	if res.Seq, err = ins.LastInsertId(); err != nil {
		return ProjectActionResult{}, ch.rollback(ctx, mutationError(err))
	}
	resultJSON, _ := json.Marshal(res)
	if _, err := tx.ExecContext(ctx, `UPDATE project_actions SET result_json=? WHERE seq=?`, string(resultJSON), res.Seq); err != nil {
		return ProjectActionResult{}, ch.rollback(ctx, mutationError(err))
	}
	if p.undoes != 0 {
		if _, err := tx.ExecContext(ctx, `UPDATE project_actions SET undone_by=? WHERE seq=? AND undone_by=0`, res.Seq, p.undoes); err != nil {
			return ProjectActionResult{}, ch.rollback(ctx, mutationError(err))
		}
	}
	if _, r := ch.commit(ctx); r.Err != nil {
		return ProjectActionResult{}, r
	}
	return res, NewStorageResult(OutcomeCommitted, nil)
}

func quoteName(n string) string { return "\u201c" + n + "\u201d" }

// ---- public actions ----

func (s *sqliteStore) CreateProject(ctx context.Context, req ProjectRequest, name, defaultDir string) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	n, err := normalizeProjectName(name)
	if err == nil {
		defaultDir, err = normalizeDefaultDir(defaultDir)
	}
	if err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	digest := requestDigest("create", []any{req.ExpectedRevision, n, defaultDir})
	return s.runProjectAction(ctx, req.Actor, req.ActionID, "create", digest, req.ExpectedRevision, nil, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
		id := newID()
		return actionPlan{
			label:  "Create project " + quoteName(n),
			images: actionImages{Projects: []projectImage{{ID: id, After: &projectRow{n, defaultDir}}}},
			result: ProjectActionResult{ProjectID: id},
		}, nil
	})
}

func (s *sqliteStore) editProject(ctx context.Context, req ProjectRequest, kind, projectID string, edit func(projectRow) (projectRow, string)) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	if projectID == "" {
		return ProjectActionResult{}, notEntered(invalid("project id required"))
	}
	probe, _ := edit(projectRow{})
	digest := requestDigest(kind, []any{req.ExpectedRevision, projectID, probe})
	return s.runProjectAction(ctx, req.Actor, req.ActionID, kind, digest, req.ExpectedRevision, nil, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
		cur, err := readProject(ctx, tx, projectID)
		if err != nil {
			return actionPlan{}, err
		}
		if cur == nil {
			return actionPlan{}, ErrProjectNotFound
		}
		next, label := edit(*cur)
		p := actionPlan{label: label, result: ProjectActionResult{ProjectID: projectID}}
		if next != *cur {
			before := *cur
			p.images.Projects = []projectImage{{ID: projectID, Before: &before, After: &next}}
		}
		return p, nil
	})
}

func (s *sqliteStore) RenameProject(ctx context.Context, req ProjectRequest, projectID, name string) (ProjectActionResult, StorageResult) {
	n, err := normalizeProjectName(name)
	if err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	return s.editProject(ctx, req, "rename", projectID, func(r projectRow) (projectRow, string) {
		label := "Rename project " + quoteName(r.Name) + " to " + quoteName(n)
		r.Name = n
		return r, label
	})
}

func (s *sqliteStore) SetProjectDefaultDir(ctx context.Context, req ProjectRequest, projectID, defaultDir string) (ProjectActionResult, StorageResult) {
	d, err := normalizeDefaultDir(defaultDir)
	if err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	return s.editProject(ctx, req, "default_dir", projectID, func(r projectRow) (projectRow, string) {
		r.DefaultDir = d
		return r, "Change default directory of " + quoteName(r.Name)
	})
}

// DeleteProject removes the project and its memberships only; its chats
// return to Unfiled and are never deleted.
func (s *sqliteStore) DeleteProject(ctx context.Context, req ProjectRequest, projectID string) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	if projectID == "" {
		return ProjectActionResult{}, notEntered(invalid("project id required"))
	}
	members, _ := projectMembers(ctx, s.db, projectID)
	digest := requestDigest("delete", []any{req.ExpectedRevision, projectID})
	return s.runProjectAction(ctx, req.Actor, req.ActionID, "delete", digest, req.ExpectedRevision, members, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
		cur, err := readProject(ctx, tx, projectID)
		if err != nil {
			return actionPlan{}, err
		}
		if cur == nil {
			return actionPlan{}, ErrProjectNotFound
		}
		ids, err := projectMembers(ctx, tx, projectID)
		if err != nil {
			return actionPlan{}, err
		}
		p := actionPlan{label: "Delete project " + quoteName(cur.Name), result: ProjectActionResult{ProjectID: projectID}}
		p.images.Projects = []projectImage{{ID: projectID, Before: cur}}
		for _, id := range ids {
			p.images.Members = append(p.images.Members, memberImage{ConversationID: id, Before: projectID})
		}
		return p, nil
	})
}

// MoveConversation files one chat into projectID, or Unfiled when empty. It
// never changes the chat's directories or content.
func (s *sqliteStore) MoveConversation(ctx context.Context, req ProjectRequest, conversationID, projectID string) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	if conversationID == "" {
		return ProjectActionResult{}, notEntered(invalid("conversation id required"))
	}
	digest := requestDigest("move", []any{req.ExpectedRevision, conversationID, projectID})
	return s.runProjectAction(ctx, req.Actor, req.ActionID, "move", digest, req.ExpectedRevision, []string{conversationID}, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
		cur, ok, err := readMembership(ctx, tx, conversationID)
		if err != nil {
			return actionPlan{}, err
		}
		if !ok {
			return actionPlan{}, ErrProjectConversationNotFound
		}
		label := "Move chat to Unfiled"
		if projectID != "" {
			dest, err := readProject(ctx, tx, projectID)
			if err != nil {
				return actionPlan{}, err
			}
			if dest == nil {
				return actionPlan{}, ErrProjectNotFound
			}
			label = "Move chat to " + quoteName(dest.Name)
		}
		p := actionPlan{label: label, result: ProjectActionResult{ProjectID: projectID}}
		if cur != projectID {
			p.images.Members = []memberImage{{ConversationID: conversationID, Before: cur, After: projectID}}
		}
		return p, nil
	})
}

// CreateProjectConversation creates a new, empty ordinary chat and files it in
// projectID as one transaction and one Undo step (kind "move", so Undo only
// unfiles it and never deletes the chat). The chat row, membership, revision
// and action record commit together or not at all, so a failure never leaves
// a row to clean up. An existing conversation ID is refused, never attached.
// requestedDir is the caller's raw directory ("" for the project default) and
// is part of the request identity; resolveDir maps it, given the project's
// default directory read in the same transaction, to the validated directory.
// A retry with the same identity replays the stored result (including
// WorkDir) even if the project's default directory changed since.
func (s *sqliteStore) CreateProjectConversation(ctx context.Context, req ProjectRequest, conversationID, projectID, requestedDir string, resolveDir func(defaultDir string) (string, error)) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	if conversationID == "" || projectID == "" || resolveDir == nil {
		return ProjectActionResult{}, notEntered(invalid("conversation id, project id and directory resolver required"))
	}
	digest := requestDigest("create_chat", []any{req.ExpectedRevision, conversationID, projectID, requestedDir})
	return s.runProjectAction(ctx, req.Actor, req.ActionID, "move", digest, req.ExpectedRevision, []string{conversationID}, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
		dest, err := readProject(ctx, tx, projectID)
		if err != nil {
			return actionPlan{}, err
		}
		if dest == nil {
			return actionPlan{}, ErrProjectNotFound
		}
		var exists int
		if err := tx.QueryRowContext(ctx, `SELECT count(*) FROM conversations WHERE id=?`, conversationID).Scan(&exists); err != nil {
			return actionPlan{}, err
		}
		if exists != 0 {
			return actionPlan{}, ErrProjectConversationExists
		}
		dir, err := resolveDir(dest.DefaultDir)
		if err != nil {
			return actionPlan{}, err
		}
		now := time.Now().Unix()
		if _, err := tx.ExecContext(ctx, `INSERT INTO conversations (id, project_dir, model, title_source, started_at, last_turn_at) VALUES (?, ?, '', 'auto', ?, ?)`, conversationID, dir, now, now); err != nil {
			return actionPlan{}, mutationError(err)
		}
		return actionPlan{
			label:  "Move chat to " + quoteName(dest.Name),
			images: actionImages{Members: []memberImage{{ConversationID: conversationID, After: projectID}}},
			result: ProjectActionResult{ProjectID: projectID, ConversationID: conversationID, WorkDir: dir},
		}, nil
	})
}

// ApplyProjectBatch applies an approved set of creations and moves as one
// transaction and one history step. Any invalid entry rejects the whole batch.
func (s *sqliteStore) ApplyProjectBatch(ctx context.Context, req ProjectRequest, batch ProjectBatch) (ProjectActionResult, StorageResult) {
	return s.applyProjectBatch(ctx, req, batch, "batch", nil, nil)
}

// applyProjectBatch is ApplyProjectBatch with an optional per-chat check run
// inside the same transaction (after the chat's current membership is read).
// digestKind and digestExtra keep differently guarded requests distinct.
func (s *sqliteStore) applyProjectBatch(ctx context.Context, req ProjectRequest, batch ProjectBatch, digestKind string, digestExtra any, check func(ctx context.Context, tx *sql.Tx, conversationID, current string) error) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	if len(batch.Moves) > maxBatchMoves || len(batch.NewProjects) > maxBatchProjects {
		return ProjectActionResult{}, notEntered(invalid("batch too large"))
	}
	news := make([]NewProject, len(batch.NewProjects))
	keys := map[string]bool{}
	for i, np := range batch.NewProjects {
		if np.Key == "" || keys[np.Key] {
			return ProjectActionResult{}, notEntered(invalid("new project keys must be distinct and non-empty"))
		}
		keys[np.Key] = true
		n, err := normalizeProjectName(np.Name)
		if err != nil {
			return ProjectActionResult{}, notEntered(err)
		}
		d, err := normalizeDefaultDir(np.DefaultDir)
		if err != nil {
			return ProjectActionResult{}, notEntered(err)
		}
		news[i] = NewProject{np.Key, n, d}
	}
	seen := map[string]bool{}
	var members []string
	for _, m := range batch.Moves {
		if m.ConversationID == "" || seen[m.ConversationID] {
			return ProjectActionResult{}, notEntered(invalid("moved conversations must be distinct and non-empty"))
		}
		seen[m.ConversationID] = true
		if m.ProjectID != "" && m.NewProjectKey != "" {
			return ProjectActionResult{}, notEntered(invalid("a move names one destination"))
		}
		if m.NewProjectKey != "" && !keys[m.NewProjectKey] {
			return ProjectActionResult{}, notEntered(invalid("unknown new project key"))
		}
		members = append(members, m.ConversationID)
	}
	payload := []any{req.ExpectedRevision, news, batch.Moves}
	if digestExtra != nil {
		payload = append(payload, digestExtra)
	}
	digest := requestDigest(digestKind, payload)
	return s.runProjectAction(ctx, req.Actor, req.ActionID, "batch", digest, req.ExpectedRevision, members, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
		created := map[string]string{}
		p := actionPlan{result: ProjectActionResult{CreatedProjects: created}}
		for _, np := range news {
			id := newID()
			created[np.Key] = id
			p.images.Projects = append(p.images.Projects, projectImage{ID: id, After: &projectRow{np.Name, np.DefaultDir}})
		}
		existing := map[string]bool{}
		moved := 0
		for _, m := range batch.Moves {
			cur, ok, err := readMembership(ctx, tx, m.ConversationID)
			if err != nil {
				return actionPlan{}, err
			}
			if !ok {
				return actionPlan{}, fmt.Errorf("%w: %s", ErrProjectConversationNotFound, m.ConversationID)
			}
			if check != nil {
				if err := check(ctx, tx, m.ConversationID, cur); err != nil {
					return actionPlan{}, err
				}
			}
			dest := m.ProjectID
			if m.NewProjectKey != "" {
				dest = created[m.NewProjectKey]
			} else if dest != "" && !existing[dest] {
				row, err := readProject(ctx, tx, dest)
				if err != nil {
					return actionPlan{}, err
				}
				if row == nil {
					return actionPlan{}, fmt.Errorf("%w: %s", ErrProjectNotFound, dest)
				}
				existing[dest] = true
			}
			if cur != dest {
				moved++
				p.images.Members = append(p.images.Members, memberImage{ConversationID: m.ConversationID, Before: cur, After: dest})
			}
		}
		p.label = fmt.Sprintf("Organize %d %s", moved, plural(moved, "chat", "chats"))
		if len(news) > 0 {
			p.label += fmt.Sprintf(" (%d new %s)", len(news), plural(len(news), "project", "projects"))
		}
		return p, nil
	})
}

func plural(n int, one, many string) string {
	if n == 1 {
		return one
	}
	return many
}

// nextUndoable is the actor's newest action that has not been undone. Undo
// steps themselves are not undoable.
func nextUndoable(ctx context.Context, q queryer, actor string) (seq int64, actionID, kind, label, imagesJSON string, err error) {
	err = q.QueryRowContext(ctx, `SELECT seq, action_id, kind, label, images_json FROM project_actions WHERE actor=? AND kind<>'undo' AND undone_by=0 ORDER BY seq DESC LIMIT 1`, actor).Scan(&seq, &actionID, &kind, &label, &imagesJSON)
	return
}

// UndoProjectAction reverses the actor's most recent action, which must be
// targetActionID (the action named by the caller's Undo label). Every
// affected record is validated against the action's after-image before
// anything is reversed, so revision changes caused by later actions that were
// already undone do not block it, while external changes to affected records
// reject the Undo without consuming the action. Unrelated writes are never
// touched. Batch-created projects that another writer renamed or added chats
// to are kept (reported in RetainedProjects) rather than deleted.
func (s *sqliteStore) UndoProjectAction(ctx context.Context, actor, actionID, targetActionID string) (ProjectActionResult, StorageResult) {
	if err := validateIdentity(actor, actionID); err != nil {
		return ProjectActionResult{}, notEntered(err)
	}
	if targetActionID == "" {
		return ProjectActionResult{}, notEntered(invalid("undo target required"))
	}
	digest := requestDigest("undo", targetActionID)
	for attempt := 0; ; attempt++ {
		rev, err := s.ProjectRevision(ctx)
		if err != nil {
			return ProjectActionResult{}, notEntered(err)
		}
		var members []string
		if _, _, _, _, imagesJSON, err := nextUndoable(ctx, s.db, actor); err == nil {
			var im actionImages
			if json.Unmarshal([]byte(imagesJSON), &im) == nil {
				for _, m := range im.Members {
					members = append(members, m.ConversationID)
				}
			}
		}
		res, r := s.runProjectAction(ctx, actor, actionID, "undo", digest, rev, members, func(ctx context.Context, tx *sql.Tx) (actionPlan, error) {
			return planUndo(ctx, tx, actor, targetActionID)
		})
		// Another writer advanced the revision between the read and admission;
		// the revision is only an admission token for Undo, so take a fresh one.
		if errors.Is(r.Err, ErrProjectRevisionConflict) && attempt < maxUndoAttempts {
			continue
		}
		return res, r
	}
}

func planUndo(ctx context.Context, tx *sql.Tx, actor, target string) (actionPlan, error) {
	seq, actionID, _, label, imagesJSON, err := nextUndoable(ctx, tx, actor)
	if errors.Is(err, sql.ErrNoRows) {
		return actionPlan{}, ErrProjectNothingToUndo
	}
	if err != nil {
		return actionPlan{}, err
	}
	if actionID != target {
		return actionPlan{}, fmt.Errorf("%w: next is %q", ErrProjectUndoStale, actionID)
	}
	var im actionImages
	if err := json.Unmarshal([]byte(imagesJSON), &im); err != nil {
		return actionPlan{}, err
	}
	var kind string
	if err := tx.QueryRowContext(ctx, `SELECT kind FROM project_actions WHERE seq=?`, seq).Scan(&kind); err != nil {
		return actionPlan{}, err
	}
	conflict := &ProjectUndoConflict{ActionID: actionID}
	moved := map[string]string{} // chat -> project it currently holds per after-image
	for _, m := range im.Members {
		cur, ok, err := readMembership(ctx, tx, m.ConversationID)
		if err != nil {
			return actionPlan{}, err
		}
		switch {
		case !ok:
			conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("chat %s no longer exists", m.ConversationID))
		case cur != m.After:
			conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("chat %s was moved by another change", m.ConversationID))
		}
		moved[m.ConversationID] = m.After
	}
	inverse := actionImages{}
	var retained []string
	restoredProjects := map[string]bool{} // projects that will exist after Undo
	removedProjects := map[string]bool{}
	for _, p := range im.Projects {
		cur, err := readProject(ctx, tx, p.ID)
		if err != nil {
			return actionPlan{}, err
		}
		switch {
		case p.Before == nil: // created by the action
			if cur == nil {
				conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("project %s was already deleted", p.ID))
				continue
			}
			ids, err := projectMembers(ctx, tx, p.ID)
			if err != nil {
				return actionPlan{}, err
			}
			external := false
			for _, id := range ids {
				if moved[id] != p.ID {
					external = true
				}
			}
			if *cur != *p.After || external {
				if kind == "create" {
					conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("project %s was changed or gained chats", quoteName(cur.Name)))
				} else {
					retained = append(retained, p.ID)
					restoredProjects[p.ID] = true
				}
				continue
			}
			removedProjects[p.ID] = true
			inverse.Projects = append(inverse.Projects, projectImage{ID: p.ID, Before: cur})
		case p.After == nil: // deleted by the action
			if cur != nil {
				conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("project %s was recreated", p.ID))
				continue
			}
			restoredProjects[p.ID] = true
			before := *p.Before
			inverse.Projects = append(inverse.Projects, projectImage{ID: p.ID, After: &before})
		default: // edited
			if cur == nil || *cur != *p.After {
				conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("project %s was changed by another change", p.ID))
				continue
			}
			before := *p.Before
			restoredProjects[p.ID] = true
			inverse.Projects = append(inverse.Projects, projectImage{ID: p.ID, Before: cur, After: &before})
		}
	}
	// Dependent validation: every chat must return to a project that exists.
	for _, m := range im.Members {
		if m.Before == "" || restoredProjects[m.Before] {
			continue
		}
		cur, err := readProject(ctx, tx, m.Before)
		if err != nil {
			return actionPlan{}, err
		}
		if cur == nil || removedProjects[m.Before] {
			conflict.Reasons = append(conflict.Reasons, fmt.Sprintf("original project %s of chat %s no longer exists", m.Before, m.ConversationID))
		}
	}
	if len(conflict.Reasons) > 0 {
		sort.Strings(conflict.Reasons)
		return actionPlan{}, conflict
	}
	for _, m := range im.Members {
		inverse.Members = append(inverse.Members, memberImage{ConversationID: m.ConversationID, Before: m.After, After: m.Before})
	}
	sort.Strings(retained)
	return actionPlan{
		label:  "Undo " + label,
		images: inverse,
		undoes: seq,
		record: true,
		result: ProjectActionResult{UndoneActionID: actionID, RetainedProjects: retained},
	}, nil
}

// ProjectSnapshot reads projects (including empty ones), memberships of
// existing chats, the revision and the actor's next Undo label consistently.
func (s *sqliteStore) ProjectSnapshot(ctx context.Context, actor string) (ProjectSnapshot, error) {
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return ProjectSnapshot{}, err
	}
	defer tx.Rollback()
	snap := ProjectSnapshot{Memberships: map[string]string{}}
	if err := tx.QueryRowContext(ctx, `SELECT revision FROM project_state WHERE singleton=1`).Scan(&snap.Revision); err != nil {
		return ProjectSnapshot{}, err
	}
	rows, err := tx.QueryContext(ctx, `SELECT p.id, p.name, p.default_dir, (SELECT count(*) FROM project_memberships m JOIN conversations c ON c.id=m.conversation_id WHERE m.project_id=p.id) FROM projects p ORDER BY p.name COLLATE NOCASE, p.id`)
	if err != nil {
		return ProjectSnapshot{}, err
	}
	for rows.Next() {
		var p ProjectInfo
		if err := rows.Scan(&p.ID, &p.Name, &p.DefaultDir, &p.Members); err != nil {
			rows.Close()
			return ProjectSnapshot{}, err
		}
		snap.Projects = append(snap.Projects, p)
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return ProjectSnapshot{}, err
	}
	rows, err = tx.QueryContext(ctx, `SELECT m.conversation_id, m.project_id FROM project_memberships m JOIN conversations c ON c.id=m.conversation_id`)
	if err != nil {
		return ProjectSnapshot{}, err
	}
	for rows.Next() {
		var c, p string
		if err := rows.Scan(&c, &p); err != nil {
			rows.Close()
			return ProjectSnapshot{}, err
		}
		snap.Memberships[c] = p
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return ProjectSnapshot{}, err
	}
	if actor != "" {
		seq, id, kind, label, _, err := nextUndoable(ctx, tx, actor)
		if err == nil {
			snap.NextUndo = &ProjectUndoLabel{ActionID: id, Kind: kind, Label: "Undo " + label, Seq: seq}
		} else if !errors.Is(err, sql.ErrNoRows) {
			return ProjectSnapshot{}, err
		}
	}
	return snap, nil
}
