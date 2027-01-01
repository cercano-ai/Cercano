// Package projectorganizer validates project-organizer model responses.
//
// This file is pure: it performs no model calls, store access or I/O. It
// checks one bounded JSON response per chunk of candidates against that
// chunk's opaque candidate references and the snapshot's existing project
// references, then consolidates validated chunks into one proposal for
// review. Labels and references are treated strictly as data. Errors are
// fixed sentinels that never echo response content, labels or references.
//
// Response schema (one JSON object per chunk, nothing else):
//
//	{
//	  "assignments": [
//	    {"chat": "c1", "project": "p2"},          // existing project ref
//	    {"chat": "c2", "new_project": "Billing"}, // proposed new project label
//	    {"chat": "c3", "review": true}            // uncertain: leave for review
//	  ]
//	}
//
// Each assignment names exactly one of "project", "new_project" or
// "review": true. Unknown fields, duplicate keys, trailing data, unknown or
// repeated chat refs, unknown project refs, invalid labels and oversize
// responses reject the whole chunk response. Candidates the model omits go
// to review.
package projectorganizer

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"strings"
	"unicode"
	"unicode/utf8"
)

// Default bounds. Callers may tighten them through Limits.
const (
	DefaultMaxResponseBytes      = 64 << 10
	DefaultMaxLabelRunes         = 120 // matches the store's project-name limit
	DefaultMaxNewProjectsInChunk = 32
	DefaultMaxNewProjectsTotal   = 64
	DefaultMaxChunkCandidates    = 500
	maxRefBytes                  = 64
	maxJSONDepth                 = 8
)

// Sentinel errors. They carry no response content and are returned unwrapped.
var (
	ErrInvalidInput         = errors.New("project organizer: invalid validation input")
	ErrResponseTooLarge     = errors.New("project organizer: response too large")
	ErrMalformedResponse    = errors.New("project organizer: malformed response")
	ErrUnknownCandidate     = errors.New("project organizer: response names an unknown chat")
	ErrDuplicateCandidate   = errors.New("project organizer: response names a chat more than once")
	ErrUnknownProject       = errors.New("project organizer: response names an unknown project")
	ErrInvalidLabel         = errors.New("project organizer: response has an invalid project label")
	ErrTooManyNewProjects   = errors.New("project organizer: too many new projects proposed")
	ErrOverlappingChunks    = errors.New("project organizer: a chat appears in more than one chunk")
	ErrMismatchedChunkInput = errors.New("project organizer: chunk result does not match its input")
)

// Limits bounds validation. Zero fields take the defaults; values above the
// defaults are clamped to them.
type Limits struct {
	MaxResponseBytes      int
	MaxLabelRunes         int
	MaxNewProjectsInChunk int
	MaxNewProjectsTotal   int
	MaxChunkCandidates    int
}

func clamp(v, def int) int {
	if v <= 0 || v > def {
		return def
	}
	return v
}

func (l Limits) normalized() Limits {
	return Limits{
		MaxResponseBytes:      clamp(l.MaxResponseBytes, DefaultMaxResponseBytes),
		MaxLabelRunes:         clamp(l.MaxLabelRunes, DefaultMaxLabelRunes),
		MaxNewProjectsInChunk: clamp(l.MaxNewProjectsInChunk, DefaultMaxNewProjectsInChunk),
		MaxNewProjectsTotal:   clamp(l.MaxNewProjectsTotal, DefaultMaxNewProjectsTotal),
		MaxChunkCandidates:    clamp(l.MaxChunkCandidates, DefaultMaxChunkCandidates),
	}
}

// ExistingProject is an existing project as presented to the model: its
// opaque ref and bounded name (conversation.OrganizerProject Ref/Name).
type ExistingProject struct {
	Ref  string
	Name string
}

// Chunk is one model request's candidate set, in presentation order
// (conversation.OrganizerCandidate refs).
type Chunk struct {
	CandidateRefs []string
}

// Destination kinds.
type Kind int

const (
	KindReview Kind = iota
	KindExisting
	KindNew
)

// Assignment is one validated destination for a candidate.
type Assignment struct {
	ChatRef    string
	Kind       Kind
	ProjectRef string // KindExisting
	Label      string // KindNew: display form (trimmed, whitespace collapsed)
}

// ChunkResult is a validated chunk: exactly one assignment per candidate, in
// the chunk's candidate order. Build it with ValidateChunk or ReviewChunk.
type ChunkResult struct {
	Assignments []Assignment
	sealed      bool
	// uncertain holds chats a validated response omitted or marked "review".
	// It is empty for ReviewChunk results and excludes chats sent to review
	// for any other reason.
	uncertain map[string]bool
}

// ExistingGroup proposes moving chats into an existing project.
type ExistingGroup struct {
	ProjectRef string
	ChatRefs   []string
}

// NewGroup proposes creating one project for chats; labels are consolidated
// across chunks by case- and whitespace-insensitive key.
type NewGroup struct {
	Label    string
	ChatRefs []string
}

// Proposal is the consolidated, review-only result. Existing groups follow
// the input project order; new groups follow first appearance; chats follow
// chunk then candidate order. Every candidate appears exactly once.
type Proposal struct {
	Existing []ExistingGroup
	New      []NewGroup
	Review   []string
}

// wire types (strict decode).
type wireResponse struct {
	Assignments *[]wireAssignment `json:"assignments"`
}

type wireAssignment struct {
	Chat       *string `json:"chat"`
	Project    *string `json:"project"`
	NewProject *string `json:"new_project"`
	Review     *bool   `json:"review"`
}

// projectIndex resolves existing refs and folded names.
type projectIndex struct {
	refs  map[string]bool
	names map[string]string // folded name -> ref; "" when ambiguous
}

func validRef(r string) bool {
	if r == "" || len(r) > maxRefBytes || !utf8.ValidString(r) {
		return false
	}
	for _, c := range r {
		if !(c == '-' || c == '_' || c == '.' || c == ':' || (c < 128 && (unicode.IsLetter(c) || unicode.IsDigit(c)))) {
			return false
		}
	}
	return true
}

func buildProjectIndex(projects []ExistingProject, lim Limits) (projectIndex, error) {
	idx := projectIndex{refs: map[string]bool{}, names: map[string]string{}}
	for _, p := range projects {
		if !validRef(p.Ref) || idx.refs[p.Ref] {
			return idx, ErrInvalidInput
		}
		idx.refs[p.Ref] = true
		// Existing names come from the store; tolerate odd ones by simply not
		// matching labels against them.
		if _, key, ok := normalizeLabel(p.Name, DefaultMaxLabelRunes); ok {
			if prev, seen := idx.names[key]; seen && prev != p.Ref {
				idx.names[key] = "" // ambiguous: never auto-match
			} else if !seen {
				idx.names[key] = p.Ref
			}
		}
	}
	return idx, nil
}

func chunkSet(chunk Chunk, lim Limits) (map[string]int, error) {
	if len(chunk.CandidateRefs) > lim.MaxChunkCandidates {
		return nil, ErrInvalidInput
	}
	set := make(map[string]int, len(chunk.CandidateRefs))
	for i, r := range chunk.CandidateRefs {
		if !validRef(r) {
			return nil, ErrInvalidInput
		}
		if _, dup := set[r]; dup {
			return nil, ErrInvalidInput
		}
		set[r] = i
	}
	return set, nil
}

// normalizeLabel trims and collapses whitespace, rejecting empty, oversize,
// invalid UTF-8, control and format (e.g. bidi override) characters. It
// returns the display form and a folded matching key.
func normalizeLabel(s string, maxRunes int) (display, key string, ok bool) {
	if !utf8.ValidString(s) {
		return "", "", false
	}
	for _, c := range s {
		if c == ' ' || c == '\t' {
			continue
		}
		if unicode.IsControl(c) || unicode.Is(unicode.Cf, c) || c == utf8.RuneError ||
			unicode.Is(unicode.Zl, c) || unicode.Is(unicode.Zp, c) || unicode.Is(unicode.Co, c) {
			return "", "", false
		}
	}
	display = strings.Join(strings.Fields(s), " ")
	if display == "" || utf8.RuneCountInString(display) > maxRunes {
		return "", "", false
	}
	return display, strings.ToLower(display), true
}

// checkJSONShape rejects duplicate object keys and excessive nesting, which
// encoding/json would otherwise accept silently, and trailing data.
func checkJSONShape(raw []byte) bool {
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	type frame struct {
		object bool
		keys   map[string]bool
		expect bool // object: next token is a key
	}
	var stack []*frame
	started := false
	for {
		tok, err := dec.Token()
		if err == io.EOF {
			return started && len(stack) == 0
		}
		if err != nil {
			return false
		}
		if started && len(stack) == 0 {
			return false // trailing value
		}
		started = true
		var top *frame
		if len(stack) > 0 {
			top = stack[len(stack)-1]
		}
		if top != nil && top.object && top.expect {
			if d, isDelim := tok.(json.Delim); isDelim && d == '}' {
				stack = stack[:len(stack)-1]
				if len(stack) > 0 {
					stack[len(stack)-1].expect = true
				}
				continue
			}
			k, isKey := tok.(string)
			if !isKey || top.keys[k] {
				return false
			}
			top.keys[k] = true
			top.expect = false
			continue
		}
		switch d := tok.(type) {
		case json.Delim:
			switch d {
			case '{', '[':
				if len(stack) >= maxJSONDepth {
					return false
				}
				stack = append(stack, &frame{object: d == '{', keys: map[string]bool{}, expect: d == '{'})
			case ']':
				stack = stack[:len(stack)-1]
				if len(stack) > 0 {
					stack[len(stack)-1].expect = true
				}
			default:
				return false
			}
		default:
			if top != nil && top.object {
				top.expect = true
			}
		}
	}
}

// ValidateChunk strictly validates one model response for chunk against the
// existing projects. On success every chunk candidate has exactly one
// assignment: existing project, new label (already redirected to an existing
// project when its name matches), or review (uncertain or omitted). Any
// violation rejects the whole response with a content-free sentinel; use
// ReviewChunk to route that chunk to review instead.
func ValidateChunk(chunk Chunk, projects []ExistingProject, raw []byte, lim Limits) (ChunkResult, error) {
	lim = lim.normalized()
	set, err := chunkSet(chunk, lim)
	if err != nil {
		return ChunkResult{}, err
	}
	idx, err := buildProjectIndex(projects, lim)
	if err != nil {
		return ChunkResult{}, err
	}
	if len(raw) > lim.MaxResponseBytes {
		return ChunkResult{}, ErrResponseTooLarge
	}
	if !utf8.Valid(raw) || !checkJSONShape(raw) {
		return ChunkResult{}, ErrMalformedResponse
	}
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.DisallowUnknownFields()
	var w wireResponse
	if dec.Decode(&w) != nil || w.Assignments == nil {
		return ChunkResult{}, ErrMalformedResponse
	}
	items := *w.Assignments
	if len(items) > lim.MaxChunkCandidates {
		return ChunkResult{}, ErrResponseTooLarge
	}

	out := make([]Assignment, len(chunk.CandidateRefs))
	assigned := make([]bool, len(chunk.CandidateRefs))
	uncertain := map[string]bool{}
	newKeys := map[string]bool{}
	for _, it := range items {
		if it.Chat == nil {
			return ChunkResult{}, ErrMalformedResponse
		}
		pos, known := set[*it.Chat]
		if !known {
			return ChunkResult{}, ErrUnknownCandidate
		}
		if assigned[pos] {
			return ChunkResult{}, ErrDuplicateCandidate
		}
		n := 0
		if it.Project != nil {
			n++
		}
		if it.NewProject != nil {
			n++
		}
		if it.Review != nil {
			if !*it.Review {
				return ChunkResult{}, ErrMalformedResponse
			}
			n++
		}
		if n != 1 {
			return ChunkResult{}, ErrMalformedResponse
		}
		a := Assignment{ChatRef: *it.Chat, Kind: KindReview}
		switch {
		case it.Review != nil:
			uncertain[a.ChatRef] = true
		case it.Project != nil:
			if !idx.refs[*it.Project] {
				return ChunkResult{}, ErrUnknownProject
			}
			a.Kind, a.ProjectRef = KindExisting, *it.Project
		case it.NewProject != nil:
			display, key, ok := normalizeLabel(*it.NewProject, lim.MaxLabelRunes)
			if !ok {
				return ChunkResult{}, ErrInvalidLabel
			}
			if ref, matched := idx.names[key]; matched {
				if ref == "" {
					a.Kind = KindReview // ambiguous existing name: let the user decide
				} else {
					a.Kind, a.ProjectRef = KindExisting, ref // prefer existing
				}
			} else {
				if !newKeys[key] {
					newKeys[key] = true
					if len(newKeys) > lim.MaxNewProjectsInChunk {
						return ChunkResult{}, ErrTooManyNewProjects
					}
				}
				a.Kind, a.Label = KindNew, display
			}
		}
		out[pos] = a
		assigned[pos] = true
	}
	for i, ok := range assigned {
		if !ok {
			out[i] = Assignment{ChatRef: chunk.CandidateRefs[i], Kind: KindReview}
			uncertain[chunk.CandidateRefs[i]] = true
		}
	}
	return ChunkResult{Assignments: out, sealed: true, uncertain: uncertain}, nil
}

// ReviewChunk routes every candidate of a chunk to review, for chunks whose
// response was rejected, cancelled, timed out or never produced.
func ReviewChunk(chunk Chunk, lim Limits) (ChunkResult, error) {
	set, err := chunkSet(chunk, lim.normalized())
	if err != nil {
		return ChunkResult{}, err
	}
	out := make([]Assignment, len(chunk.CandidateRefs))
	for r, i := range set {
		out[i] = Assignment{ChatRef: r, Kind: KindReview}
	}
	return ChunkResult{Assignments: out, sealed: true}, nil
}

// Consolidate merges validated chunk results into one proposal. New labels
// with the same folded key across chunks become one group (first display form
// wins); labels matching an existing project name join that project. A chat
// in more than one chunk, an unsealed result or exceeding the new-project
// total is rejected.
func Consolidate(projects []ExistingProject, results []ChunkResult, lim Limits) (Proposal, error) {
	lim = lim.normalized()
	idx, err := buildProjectIndex(projects, lim)
	if err != nil {
		return Proposal{}, err
	}
	seen := map[string]bool{}
	existing := map[string][]string{}
	newIdx := map[string]int{}
	p := Proposal{Existing: []ExistingGroup{}, New: []NewGroup{}, Review: []string{}}
	for _, r := range results {
		if !r.sealed {
			return Proposal{}, ErrMismatchedChunkInput
		}
		for _, a := range r.Assignments {
			if seen[a.ChatRef] {
				return Proposal{}, ErrOverlappingChunks
			}
			seen[a.ChatRef] = true
			switch a.Kind {
			case KindExisting:
				if !idx.refs[a.ProjectRef] {
					return Proposal{}, ErrMismatchedChunkInput
				}
				existing[a.ProjectRef] = append(existing[a.ProjectRef], a.ChatRef)
			case KindNew:
				display, key, ok := normalizeLabel(a.Label, lim.MaxLabelRunes)
				if !ok {
					return Proposal{}, ErrMismatchedChunkInput
				}
				if ref, matched := idx.names[key]; matched {
					if ref == "" {
						p.Review = append(p.Review, a.ChatRef)
					} else {
						existing[ref] = append(existing[ref], a.ChatRef)
					}
					continue
				}
				i, ok := newIdx[key]
				if !ok {
					if len(p.New) >= lim.MaxNewProjectsTotal {
						return Proposal{}, ErrTooManyNewProjects
					}
					i = len(p.New)
					newIdx[key] = i
					p.New = append(p.New, NewGroup{Label: display})
				}
				p.New[i].ChatRefs = append(p.New[i].ChatRefs, a.ChatRef)
			default:
				p.Review = append(p.Review, a.ChatRef)
			}
		}
	}
	for _, pr := range projects {
		if chats := existing[pr.Ref]; len(chats) > 0 {
			p.Existing = append(p.Existing, ExistingGroup{ProjectRef: pr.Ref, ChatRefs: chats})
		}
	}
	return p, nil
}
