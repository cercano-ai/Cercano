package conversation

import (
	"context"
	"errors"
	"fmt"
	"sort"
	"strings"
	"unicode"
	"unicode/utf8"
)

// Organizer eligibility snapshot (internal, read-only).
//
// BuildOrganizerSnapshot gathers the minimum metadata the project organizer
// may analyze: bounded titles, folder base names, existing project names,
// aggregate folder associations per project and, only when explicitly
// requested, the already-stored recap text. It never reads turns, files or
// full paths, never generates a recap and never writes. Chats and projects are
// identified by opaque per-snapshot references; the mapping back to real IDs
// is returned separately in OrganizerReferences, which cannot be serialized.

const (
	organizerDefaultPageSize      = 200
	organizerMaxPageSize          = 500
	organizerDefaultMaxCandidates = maxBatchMoves
	organizerMaxCandidates        = maxBatchMoves
	organizerMaxTitleRunes        = 160
	organizerMaxFolderRunes       = 80
	organizerMaxProjectNameRunes  = maxProjectNameRunes
	organizerMaxRecapRunes        = 800
	organizerMaxProjectFolders    = 8
	organizerMaxAttempts          = 3
)

// ErrOrganizerSnapshotStale reports that project organization kept changing
// while the snapshot was being read. Nothing was written; retry later.
var ErrOrganizerSnapshotStale = errors.New("organizer snapshot: project organization changed during read")

// errOrganizerReferencesNotSerializable guards against accidentally sending
// the real-ID mapping anywhere.
var errOrganizerReferencesNotSerializable = errors.New("organizer references are not serializable")

// OrganizerSnapshotOptions selects the scope of one analysis. Both opt-ins
// default to off and apply to this snapshot only.
type OrganizerSnapshotOptions struct {
	// IncludeArchived adds archived unfiled chats (and archived members to
	// project associations). Off by default.
	IncludeArchived bool
	// IncludeRecaps adds each candidate's saved recap, read from stored
	// metadata only. Off by default; when off the recap column is not read.
	IncludeRecaps bool
	// PageSize bounds each store read (default 200, max 500).
	PageSize int
	// MaxCandidates bounds the snapshot (default and max maxBatchMoves).
	MaxCandidates int
}

// OrganizerCandidate is one unfiled chat, identified only by Ref.
type OrganizerCandidate struct {
	Ref      string
	Title    string
	Folder   string `json:",omitempty"` // base name of the chat's folder
	Archived bool   `json:",omitempty"`
	Recap    string `json:",omitempty"` // only with IncludeRecaps
}

// OrganizerFolderCount is an aggregate association: how many member chats of
// a project live in a folder with this base name.
type OrganizerFolderCount struct {
	Folder string
	Chats  int
}

// OrganizerProject is an existing project, identified only by Ref.
type OrganizerProject struct {
	Ref           string
	Name          string
	DefaultFolder string `json:",omitempty"` // base name of the default directory
	Members       int
	Folders       []OrganizerFolderCount `json:",omitempty"`
}

// OrganizerSnapshot is the serializable analysis input. It holds no real IDs,
// full paths, transcript text or file content.
type OrganizerSnapshot struct {
	Revision        int64 `json:"-"` // for stale-proposal checks; not model input
	IncludeArchived bool
	IncludeRecaps   bool
	Projects        []OrganizerProject
	Candidates      []OrganizerCandidate
	// Truncated reports that more eligible chats existed than MaxCandidates.
	Truncated bool `json:",omitempty"`
}

// OrganizerReferences maps opaque refs back to real IDs for validation at
// apply time. It is deliberately unexported-field-only and refuses JSON.
type OrganizerReferences struct {
	conversations map[string]string
	projects      map[string]string
}

// Conversation resolves a candidate reference.
func (r *OrganizerReferences) Conversation(ref string) (string, bool) {
	if r == nil {
		return "", false
	}
	id, ok := r.conversations[ref]
	return id, ok
}

// Project resolves an existing-project reference.
func (r *OrganizerReferences) Project(ref string) (string, bool) {
	if r == nil {
		return "", false
	}
	id, ok := r.projects[ref]
	return id, ok
}

// Len reports how many candidate and project references exist.
func (r *OrganizerReferences) Len() (candidates, projects int) {
	if r == nil {
		return 0, 0
	}
	return len(r.conversations), len(r.projects)
}

// MarshalJSON always fails so the mapping cannot leak into a request or log.
func (*OrganizerReferences) MarshalJSON() ([]byte, error) {
	return nil, errOrganizerReferencesNotSerializable
}

// MarshalText always fails for the same reason.
func (*OrganizerReferences) MarshalText() ([]byte, error) {
	return nil, errOrganizerReferencesNotSerializable
}

// String never renders IDs.
func (r *OrganizerReferences) String() string {
	c, p := r.Len()
	return fmt.Sprintf("OrganizerReferences{candidates:%d projects:%d}", c, p)
}

// GoString never renders IDs.
func (r *OrganizerReferences) GoString() string { return r.String() }

func (o OrganizerSnapshotOptions) normalized() OrganizerSnapshotOptions {
	if o.PageSize <= 0 {
		o.PageSize = organizerDefaultPageSize
	}
	if o.PageSize > organizerMaxPageSize {
		o.PageSize = organizerMaxPageSize
	}
	if o.MaxCandidates <= 0 || o.MaxCandidates > organizerMaxCandidates {
		o.MaxCandidates = organizerDefaultMaxCandidates
	}
	return o
}

// BuildOrganizerSnapshot reads every eligible chat (main, with turns, not
// filed in an existing project, not archived unless requested) in bounded
// keyset pages, plus existing projects and their aggregate folder
// associations. If the project revision changes during the read it retries a
// bounded number of times, then returns ErrOrganizerSnapshotStale.
func (s *sqliteStore) BuildOrganizerSnapshot(ctx context.Context, opts OrganizerSnapshotOptions) (OrganizerSnapshot, *OrganizerReferences, error) {
	opts = opts.normalized()
	for attempt := 0; attempt < organizerMaxAttempts; attempt++ {
		snap, refs, stable, err := s.organizerSnapshotOnce(ctx, opts)
		if err != nil {
			return OrganizerSnapshot{}, nil, err
		}
		if stable {
			return snap, refs, nil
		}
	}
	return OrganizerSnapshot{}, nil, ErrOrganizerSnapshotStale
}

func (s *sqliteStore) organizerRevision(ctx context.Context) (int64, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return 0, err
	}
	var rev int64
	err := s.db.QueryRowContext(ctx, `SELECT revision FROM project_state WHERE singleton=1`).Scan(&rev)
	return rev, err
}

func (s *sqliteStore) organizerSnapshotOnce(ctx context.Context, opts OrganizerSnapshotOptions) (OrganizerSnapshot, *OrganizerReferences, bool, error) {
	before, err := s.organizerRevision(ctx)
	if err != nil {
		return OrganizerSnapshot{}, nil, false, err
	}
	snap := OrganizerSnapshot{Revision: before, IncludeArchived: opts.IncludeArchived, IncludeRecaps: opts.IncludeRecaps, Projects: []OrganizerProject{}, Candidates: []OrganizerCandidate{}}
	refs := &OrganizerReferences{conversations: map[string]string{}, projects: map[string]string{}}

	if err := s.organizerProjects(ctx, opts, &snap, refs); err != nil {
		return OrganizerSnapshot{}, nil, false, err
	}

	seen := map[string]bool{}
	var cursorAt int64
	var cursorID string
	first := true
	for {
		page, err := s.organizerCandidatePage(ctx, opts, first, cursorAt, cursorID)
		if err != nil {
			return OrganizerSnapshot{}, nil, false, err
		}
		for _, row := range page {
			cursorAt, cursorID = row.lastTurnAt, row.id
			if seen[row.id] {
				continue
			}
			if len(snap.Candidates) >= opts.MaxCandidates {
				snap.Truncated = true
				break
			}
			seen[row.id] = true
			ref := fmt.Sprintf("c%d", len(snap.Candidates)+1)
			refs.conversations[ref] = row.id
			c := OrganizerCandidate{
				Ref:      ref,
				Title:    boundLabel(row.title, organizerMaxTitleRunes),
				Folder:   boundLabel(folderBase(row.dir), organizerMaxFolderRunes),
				Archived: row.archived,
			}
			if opts.IncludeRecaps {
				c.Recap = boundLabel(row.recap, organizerMaxRecapRunes)
			}
			snap.Candidates = append(snap.Candidates, c)
		}
		first = false
		if snap.Truncated || len(page) < opts.PageSize {
			break
		}
	}

	after, err := s.organizerRevision(ctx)
	if err != nil {
		return OrganizerSnapshot{}, nil, false, err
	}
	return snap, refs, after == before, nil
}

type organizerRow struct {
	id, title, dir, recap string
	lastTurnAt            int64
	archived              bool
}

// organizerCandidatePage reads one keyset page ordered by (last_turn_at, id)
// descending. The recap column is selected only when recaps were requested;
// turns are consulted only for existence, never read.
func (s *sqliteStore) organizerCandidatePage(ctx context.Context, opts OrganizerSnapshotOptions, first bool, cursorAt int64, cursorID string) ([]organizerRow, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	recapCol := `''`
	if opts.IncludeRecaps {
		recapCol = `c.recap`
	}
	query := `SELECT c.id, c.title, c.project_dir, c.last_turn_at, c.archived, ` + recapCol + `
		FROM conversations c
		WHERE c.kind = 'main'
		  AND EXISTS (SELECT 1 FROM turns t WHERE t.conversation_id = c.id)
		  AND NOT EXISTS (SELECT 1 FROM project_memberships m JOIN projects p ON p.id = m.project_id WHERE m.conversation_id = c.id)
		  AND (? = 1 OR c.archived = 0)
		  AND (? = 1 OR c.last_turn_at < ? OR (c.last_turn_at = ? AND c.id < ?))
		ORDER BY c.last_turn_at DESC, c.id DESC
		LIMIT ?`
	rows, err := s.db.QueryContext(ctx, query, boolInt(opts.IncludeArchived), boolInt(first), cursorAt, cursorAt, cursorID, opts.PageSize)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var out []organizerRow
	for rows.Next() {
		var r organizerRow
		if err := rows.Scan(&r.id, &r.title, &r.dir, &r.lastTurnAt, &r.archived, &r.recap); err != nil {
			return nil, err
		}
		out = append(out, r)
	}
	return out, rows.Err()
}

// organizerProjects reads existing projects (including empty ones) and the
// aggregate folder base-name counts of their member chats. Only counts are
// exposed; no member chat title, ID or recap.
func (s *sqliteStore) organizerProjects(ctx context.Context, opts OrganizerSnapshotOptions, snap *OrganizerSnapshot, refs *OrganizerReferences) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return err
	}
	type proj struct {
		id, name, dir string
		folders       map[string]int
		members       int
	}
	var list []*proj
	byID := map[string]*proj{}
	rows, err := s.db.QueryContext(ctx, `SELECT id, name, default_dir FROM projects ORDER BY name COLLATE NOCASE, id`)
	if err != nil {
		return err
	}
	for rows.Next() {
		p := &proj{folders: map[string]int{}}
		if err := rows.Scan(&p.id, &p.name, &p.dir); err != nil {
			rows.Close()
			return err
		}
		list = append(list, p)
		byID[p.id] = p
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return err
	}
	rows, err = s.db.QueryContext(ctx, `SELECT m.project_id, c.project_dir
		FROM project_memberships m JOIN conversations c ON c.id = m.conversation_id
		WHERE c.kind = 'main' AND (? = 1 OR c.archived = 0)`, boolInt(opts.IncludeArchived))
	if err != nil {
		return err
	}
	for rows.Next() {
		var pid, dir string
		if err := rows.Scan(&pid, &dir); err != nil {
			rows.Close()
			return err
		}
		if p := byID[pid]; p != nil {
			p.members++
			if f := boundLabel(folderBase(dir), organizerMaxFolderRunes); f != "" {
				p.folders[f]++
			}
		}
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return err
	}
	for i, p := range list {
		ref := fmt.Sprintf("p%d", i+1)
		refs.projects[ref] = p.id
		op := OrganizerProject{
			Ref:           ref,
			Name:          boundLabel(p.name, organizerMaxProjectNameRunes),
			DefaultFolder: boundLabel(folderBase(p.dir), organizerMaxFolderRunes),
			Members:       p.members,
		}
		for f, n := range p.folders {
			op.Folders = append(op.Folders, OrganizerFolderCount{Folder: f, Chats: n})
		}
		sort.Slice(op.Folders, func(a, b int) bool {
			if op.Folders[a].Chats != op.Folders[b].Chats {
				return op.Folders[a].Chats > op.Folders[b].Chats
			}
			return op.Folders[a].Folder < op.Folders[b].Folder
		})
		if len(op.Folders) > organizerMaxProjectFolders {
			op.Folders = op.Folders[:organizerMaxProjectFolders]
		}
		snap.Projects = append(snap.Projects, op)
	}
	return nil
}

func boolInt(b bool) int {
	if b {
		return 1
	}
	return 0
}

// folderBase returns the last element of a stored directory, accepting both
// separators, so no full path leaves the store. Roots and empty yield "".
func folderBase(dir string) string {
	d := strings.TrimRight(strings.TrimSpace(dir), `/\`)
	if i := strings.LastIndexAny(d, `/\`); i >= 0 {
		d = d[i+1:]
	}
	if len(d) == 2 && d[1] == ':' { // bare Windows drive
		return ""
	}
	if d == "~" {
		return ""
	}
	return d
}

// boundLabel makes stored text safe to treat as bounded data: invalid UTF-8
// and control characters become spaces, whitespace collapses, path-like tokens
// are reduced to their base name, and the result is truncated by runes.
func boundLabel(s string, maxRunes int) string {
	if !utf8.ValidString(s) {
		s = strings.ToValidUTF8(s, " ")
	}
	s = strings.Map(func(r rune) rune {
		if unicode.IsControl(r) || unicode.Is(unicode.Cf, r) {
			return ' '
		}
		return r
	}, s)
	fields := strings.Fields(s)
	for i, f := range fields {
		if looksLikePath(f) {
			fields[i] = folderBase(f)
		}
	}
	s = strings.Join(fields, " ")
	if utf8.RuneCountInString(s) > maxRunes {
		r := []rune(s)
		s = strings.TrimSpace(string(r[:maxRunes]))
	}
	return s
}

// looksLikePath matches absolute or home-relative paths with at least one
// separator after the root (e.g. /Users/x/repo, ~/src/a, C:\work\b).
func looksLikePath(f string) bool {
	f = strings.Trim(f, `"'()[]<>,;`)
	switch {
	case strings.HasPrefix(f, "~/"), strings.HasPrefix(f, `~\`):
		return true
	case strings.HasPrefix(f, "/") && strings.Count(f, "/") >= 2:
		return true
	case len(f) > 3 && f[1] == ':' && (f[2] == '\\' || f[2] == '/') && unicode.IsLetter(rune(f[0])):
		return true
	case strings.HasPrefix(f, `\\`):
		return true
	}
	return false
}
