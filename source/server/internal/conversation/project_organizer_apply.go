package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
)

// ErrOrganizerCandidateChanged reports that a reviewed chat is no longer an
// eligible unfiled candidate (filed elsewhere, archived outside the
// requested scope, deleted or no longer user-facing). Nothing is written.
var ErrOrganizerCandidateChanged = errors.New("organizer: a reviewed chat changed since analysis")

// OrganizerCounts is a cheap, model-free summary for the organizer
// invitation and scope step.
type OrganizerCounts struct {
	Revision        int64
	Unfiled         int // eligible unfiled chats that are not archived
	ArchivedUnfiled int // eligible unfiled archived chats
	Projects        int
	// Truncated reports that one analysis cannot cover every eligible chat.
	Truncated bool
}

// OrganizerApplyGuard scopes an organizer batch to what was reviewed.
type OrganizerApplyGuard struct {
	// ReviewID is folded into the request digest so a retry must name the
	// same review.
	ReviewID string
	// IncludeArchived permits archived chats (the analysis opted in).
	IncludeArchived bool
}

// OrganizerStore is implemented by the SQLite store. It is separate from
// ProjectStore so existing implementations and fakes are unaffected.
type OrganizerStore interface {
	BuildOrganizerSnapshot(ctx context.Context, opts OrganizerSnapshotOptions) (OrganizerSnapshot, *OrganizerReferences, error)
	OrganizerCounts(ctx context.Context) (OrganizerCounts, error)
	ApplyOrganizerBatch(ctx context.Context, req ProjectRequest, batch ProjectBatch, guard OrganizerApplyGuard) (ProjectActionResult, StorageResult)
}

var _ OrganizerStore = (*sqliteStore)(nil)

// OrganizerCounts counts eligible unfiled chats with the same eligibility as
// BuildOrganizerSnapshot, in one read transaction. It reads no titles,
// recaps, paths or turns (turn existence only).
func (s *sqliteStore) OrganizerCounts(ctx context.Context) (OrganizerCounts, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return OrganizerCounts{}, err
	}
	tx, err := s.db.BeginTx(ctx, &sql.TxOptions{ReadOnly: true})
	if err != nil {
		return OrganizerCounts{}, err
	}
	defer tx.Rollback()
	var out OrganizerCounts
	if err := tx.QueryRowContext(ctx, `SELECT revision FROM project_state WHERE singleton=1`).Scan(&out.Revision); err != nil {
		return OrganizerCounts{}, err
	}
	if err := tx.QueryRowContext(ctx, `SELECT
			COALESCE(SUM(CASE WHEN c.archived = 0 THEN 1 ELSE 0 END), 0),
			COALESCE(SUM(CASE WHEN c.archived <> 0 THEN 1 ELSE 0 END), 0)
		FROM conversations c
		WHERE c.kind = 'main'
		  AND EXISTS (SELECT 1 FROM turns t WHERE t.conversation_id = c.id)
		  AND NOT EXISTS (SELECT 1 FROM project_memberships m JOIN projects p ON p.id = m.project_id WHERE m.conversation_id = c.id)`).Scan(&out.Unfiled, &out.ArchivedUnfiled); err != nil {
		return OrganizerCounts{}, err
	}
	if err := tx.QueryRowContext(ctx, `SELECT count(*) FROM projects`).Scan(&out.Projects); err != nil {
		return OrganizerCounts{}, err
	}
	out.Truncated = out.Unfiled > organizerMaxCandidates
	return out, nil
}

// ApplyOrganizerBatch applies a reviewed organizer proposal through the
// normal batch path (one transaction, one history step, one Undo) and, in
// the same transaction, requires every moved chat to still be an unfiled,
// user-facing chat, archived only when the analysis included archived chats.
// Any violation rolls back the whole batch with ErrOrganizerCandidateChanged.
// req.ExpectedRevision is the review's revision, so any intervening project
// change is a revision conflict; a retry with the same identity and request
// replays the stored result even after the revision moved on.
func (s *sqliteStore) ApplyOrganizerBatch(ctx context.Context, req ProjectRequest, batch ProjectBatch, guard OrganizerApplyGuard) (ProjectActionResult, StorageResult) {
	if guard.ReviewID == "" {
		return ProjectActionResult{}, notEntered(invalid("review id required"))
	}
	if len(batch.Moves) == 0 {
		return ProjectActionResult{}, notEntered(invalid("nothing to apply"))
	}
	for _, m := range batch.Moves {
		if m.ProjectID == "" && m.NewProjectKey == "" {
			return ProjectActionResult{}, notEntered(invalid("organizer moves need a destination"))
		}
	}
	extra := struct {
		Review          string
		IncludeArchived bool
	}{guard.ReviewID, guard.IncludeArchived}
	return s.applyProjectBatch(ctx, req, batch, "organizer_batch", extra, func(ctx context.Context, tx *sql.Tx, id, current string) error {
		if current != "" {
			return fmt.Errorf("%w: a chat was filed elsewhere", ErrOrganizerCandidateChanged)
		}
		var kind string
		var archived bool
		var turns int
		err := tx.QueryRowContext(ctx, `SELECT c.kind, c.archived, EXISTS (SELECT 1 FROM turns t WHERE t.conversation_id = c.id) FROM conversations c WHERE c.id=?`, id).Scan(&kind, &archived, &turns)
		if errors.Is(err, sql.ErrNoRows) {
			return fmt.Errorf("%w: a chat no longer exists", ErrOrganizerCandidateChanged)
		}
		if err != nil {
			return err
		}
		if kind != "main" || turns == 0 {
			return fmt.Errorf("%w: a chat is no longer eligible", ErrOrganizerCandidateChanged)
		}
		if archived && !guard.IncludeArchived {
			return fmt.Errorf("%w: a chat was archived", ErrOrganizerCandidateChanged)
		}
		return nil
	})
}
