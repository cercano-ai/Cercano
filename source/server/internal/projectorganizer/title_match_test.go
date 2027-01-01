package projectorganizer

import (
	"context"
	"errors"
	"reflect"
	"strings"
	"testing"

	"cercano/source/server/internal/conversation"
)

// titleSnapshot builds a synthetic snapshot; candidate i has ref "s<i+1>"
// (sent to the model as "c<i+1>") and project i has ref "sp<i+1>".
func titleSnapshot(projects []string, titles ...string) conversation.OrganizerSnapshot {
	var s conversation.OrganizerSnapshot
	for i, n := range projects {
		s.Projects = append(s.Projects, conversation.OrganizerProject{Ref: "sp" + string(rune('1'+i)), Name: n})
	}
	for i, n := range titles {
		s.Candidates = append(s.Candidates, conversation.OrganizerCandidate{Ref: "s" + string(rune('1'+i)), Title: n})
	}
	return s
}

// analyzeTitles runs Analyze with one scripted reply per chunk; a reply of
// "error" fails that provider call.
func analyzeTitles(t *testing.T, snap conversation.OrganizerSnapshot, perChunk int, replies ...string) Result {
	t.Helper()
	isolate(t)
	p := &capture{reply: func(n int, _ dataPayload) (string, error) {
		if replies[n-1] == "error" {
			return "", errors.New("synthetic failure")
		}
		return `{"assignments":[` + replies[n-1] + `]}`, nil
	}}
	res, err := Analyze(context.Background(), snap, p, Options{ChunkCandidates: perChunk})
	if err != nil {
		t.Fatal(err)
	}
	if len(p.requests()) != len(replies) {
		t.Fatalf("calls = %d, want %d", len(p.requests()), len(replies))
	}
	assertHomeEmpty(t)
	return res
}

func wantProposal(t *testing.T, got, want Proposal) {
	t.Helper()
	if want.Existing == nil {
		want.Existing = []ExistingGroup{}
	}
	if want.New == nil {
		want.New = []NewGroup{}
	}
	if want.Review == nil {
		want.Review = []string{}
	}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got  %+v\nwant %+v", got, want)
	}
}

func TestTitleMatchOmittedAndExplicitReview(t *testing.T) {
	for name, reply := range map[string]string{"omitted": ``, "review": `{"chat":"c1","review":true}`} {
		t.Run(name, func(t *testing.T) {
			res := analyzeTitles(t, titleSnapshot([]string{"Zephyrix"}, "Zephyrix login bug"), 0, reply)
			wantProposal(t, res.Proposal, Proposal{Existing: []ExistingGroup{{"sp1", []string{"s1"}}}})
		})
	}
}

func TestTitleMatchProposedGroupsAcrossChunks(t *testing.T) {
	// The group is proposed only in the second chunk; chat order is kept.
	res := analyzeTitles(t, titleSnapshot(nil, "zephyrix login", "Other", "Kickoff", "fix ZEPHYRIX"), 2,
		`{"chat":"c1","review":true}`, `{"chat":"c3","new_project":"Zephyrix"}`)
	wantProposal(t, res.Proposal, Proposal{New: []NewGroup{{"Zephyrix", []string{"s1", "s3", "s4"}}}, Review: []string{"s2"}})
}

func TestTitleMatchSkipsFailedAndRejectedChunks(t *testing.T) {
	titles := []string{"Zephyrix one", "Zephyrix two", "Zephyrix three", "Quillon four"}
	res := analyzeTitles(t, titleSnapshot([]string{"Zephyrix"}, titles...), 1,
		"error",
		// Rejected (unknown project): its valid-looking label is not used either.
		`{"chat":"c2","new_project":"Quillon"},{"chat":"c9","review":true}`,
		``, ``)
	if res.FailedChunks != 1 || res.RejectedChunks != 1 {
		t.Fatalf("failed=%d rejected=%d", res.FailedChunks, res.RejectedChunks)
	}
	wantProposal(t, res.Proposal, Proposal{
		Existing: []ExistingGroup{{"sp1", []string{"s3"}}},
		Review:   []string{"s1", "s2", "s4"},
	})
}

func TestTitleMatchKeepsPositiveAssignments(t *testing.T) {
	res := analyzeTitles(t, titleSnapshot([]string{"Zephyrix", "Billing"}, "Zephyrix invoices", "Zephyrix app", "Zephyrix key"), 0,
		`{"chat":"c1","project":"p2"},{"chat":"c2","new_project":"Mobile"},{"chat":"c3","new_project":"/etc/passwd"}`)
	// The withheld unsafe label was a positive choice, not uncertainty.
	if res.FilteredLabels != 1 {
		t.Fatalf("filtered = %d", res.FilteredLabels)
	}
	wantProposal(t, res.Proposal, Proposal{
		Existing: []ExistingGroup{{"sp2", []string{"s1"}}},
		New:      []NewGroup{{"Mobile", []string{"s2"}}},
		Review:   []string{"s3"},
	})
}

func TestTitleMatchAmbiguousNewLabelStaysInReview(t *testing.T) {
	// "Dup" names two projects, so validation sends the chat to review. That
	// was a positive answer; the title must not redirect it to Zephyrix.
	res := analyzeTitles(t, titleSnapshot([]string{"Dup", "dup", "Zephyrix"}, "Zephyrix bug"), 0, `{"chat":"c1","new_project":"DUP"}`)
	wantProposal(t, res.Proposal, Proposal{Review: []string{"s1"}})
}

func TestTitleMatchNames(t *testing.T) {
	long := strings.Repeat("x ", 76) + "Zephyrixology" // the 160-rune cut leaves "Zephyrix"
	cases := []struct {
		name, title string
		projects    []string
		want        string // project ref; "" means review
	}{
		{"case and punctuation", "Fix (zEPHYRIX): login", []string{"Zephyrix"}, "sp1"},
		{"possessive", "Zephyrix's login", []string{"Zephyrix"}, "sp1"},
		{"multiword spacing", "the docs \t SITE build", []string{"Docs  Site"}, "sp1"},
		{"repeated name", "Zephyrix and zephyrix", []string{"Zephyrix"}, "sp1"},
		{"later whole word", "Zephyrixology vs Zephyrix", []string{"Zephyrix"}, "sp1"},
		{"unicode", "Fix ÉCLAIR oven", []string{"Éclair"}, "sp1"},
		{"symbol name", "Port C++ parser", []string{"C++"}, "sp1"},
		{"suffix substring", "Zephyrixology", []string{"Zephyrix"}, ""},
		{"prefix substring", "MyZephyrix", []string{"Zephyrix"}, ""},
		{"digit boundary", "Zephyrix2 bug", []string{"Zephyrix"}, ""},
		{"underscore boundary", "zephyrix_login", []string{"Zephyrix"}, ""},
		{"unicode letter boundary", "Zephyrixé", []string{"Zephyrix"}, ""},
		{"combining mark boundary", "Zephyrix\u0301", []string{"Zephyrix"}, ""},
		{"partial name", "Docs build", []string{"Docs Site"}, ""},
		{"two projects", "Zephyrix and Billing", []string{"Zephyrix", "Billing"}, ""},
		{"nested names", "Mobile App crash", []string{"Mobile", "Mobile App"}, ""},
		{"duplicate names", "Zephyrix bug", []string{"Zephyrix", "ZEPHYRIX"}, ""},
		{"punctuation-only name", "a - b", []string{"-"}, ""},
		{"redaction marker in title", "see /srv/private/notes", []string{"Path"}, ""},
		{"name inside redacted text", "password: Zephyrix", []string{"Zephyrix"}, ""},
		{"redacted project name", "key " + fakeAWS, []string{fakeAWS}, ""},
		{"word cut by sent-title limit", long, []string{"Zephyrix"}, ""},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			res := analyzeTitles(t, titleSnapshot(tc.projects, tc.title), 0, ``)
			if tc.want == "" {
				wantProposal(t, res.Proposal, Proposal{Review: []string{"s1"}})
				return
			}
			wantProposal(t, res.Proposal, Proposal{Existing: []ExistingGroup{{tc.want, []string{"s1"}}}})
		})
	}
}

func TestTitleMatchAmbiguousBetweenExistingAndProposed(t *testing.T) {
	res := analyzeTitles(t, titleSnapshot([]string{"Zephyrix"}, "Kickoff", "Zephyrix Quillon"), 0, `{"chat":"c1","new_project":"Quillon"}`)
	wantProposal(t, res.Proposal, Proposal{New: []NewGroup{{"Quillon", []string{"s1"}}}, Review: []string{"s2"}})
}

func TestTitleMatchCanceledReturnsNoProposal(t *testing.T) {
	isolate(t)
	ctx, cancel := context.WithCancel(context.Background())
	p := TextProviderFunc(func(context.Context, Request) (string, error) {
		cancel()
		return `{"assignments":[]}`, nil
	})
	res, err := Analyze(ctx, titleSnapshot([]string{"Zephyrix"}, "Zephyrix bug"), p, Options{})
	if err != ErrCanceled || !reflect.DeepEqual(res, Result{}) {
		t.Fatalf("got %+v %v", res, err)
	}
}
