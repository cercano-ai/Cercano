package projectorganizer

import (
	"errors"
	"reflect"
	"strings"
	"testing"
)

func isolate(t *testing.T) {
	t.Helper()
	t.Setenv("HOME", t.TempDir())
}

var projects = []ExistingProject{{Ref: "p1", Name: "Billing"}, {Ref: "p2", Name: "Docs Site"}}

func chunk(refs ...string) Chunk { return Chunk{CandidateRefs: refs} }

func TestValidateChunkHappyPathAndOmittedToReview(t *testing.T) {
	isolate(t)
	raw := `{"assignments":[
		{"chat":"c2","project":"p2"},
		{"chat":"c1","new_project":"  Mobile   App "},
		{"chat":"c3","review":true}]}`
	got, err := ValidateChunk(chunk("c1", "c2", "c3", "c4"), projects, []byte(raw), Limits{})
	if err != nil {
		t.Fatal(err)
	}
	want := []Assignment{
		{ChatRef: "c1", Kind: KindNew, Label: "Mobile App"},
		{ChatRef: "c2", Kind: KindExisting, ProjectRef: "p2"},
		{ChatRef: "c3", Kind: KindReview},
		{ChatRef: "c4", Kind: KindReview},
	}
	if !reflect.DeepEqual(got.Assignments, want) {
		t.Fatalf("got %+v", got.Assignments)
	}
}

func TestValidateChunkPrefersExistingName(t *testing.T) {
	isolate(t)
	raw := `{"assignments":[{"chat":"c1","new_project":"docs  SITE"}]}`
	got, err := ValidateChunk(chunk("c1"), projects, []byte(raw), Limits{})
	if err != nil {
		t.Fatal(err)
	}
	if a := got.Assignments[0]; a.Kind != KindExisting || a.ProjectRef != "p2" {
		t.Fatalf("got %+v", a)
	}
	// Ambiguous existing names go to review rather than guessing.
	dup := append([]ExistingProject{}, projects...)
	dup = append(dup, ExistingProject{Ref: "p3", Name: "billing"})
	got, err = ValidateChunk(chunk("c1"), dup, []byte(`{"assignments":[{"chat":"c1","new_project":"Billing"}]}`), Limits{})
	if err != nil || got.Assignments[0].Kind != KindReview {
		t.Fatalf("got %+v %v", got.Assignments, err)
	}
}

func TestValidateChunkRejections(t *testing.T) {
	isolate(t)
	secret := "SECRET-/Users/alice/private"
	cases := []struct {
		name string
		raw  string
		want error
	}{
		{"not json", `nope ` + secret, ErrMalformedResponse},
		{"empty", ``, ErrMalformedResponse},
		{"missing assignments", `{}`, ErrMalformedResponse},
		{"null assignments", `{"assignments":null}`, ErrMalformedResponse},
		{"unknown top field", `{"assignments":[],"note":"` + secret + `"}`, ErrMalformedResponse},
		{"unknown item field", `{"assignments":[{"chat":"c1","review":true,"why":"x"}]}`, ErrMalformedResponse},
		{"duplicate key", `{"assignments":[{"chat":"c1","chat":"c2","review":true}]}`, ErrMalformedResponse},
		{"duplicate top key", `{"assignments":[],"assignments":[]}`, ErrMalformedResponse},
		{"trailing", `{"assignments":[]} {"assignments":[]}`, ErrMalformedResponse},
		{"two destinations", `{"assignments":[{"chat":"c1","project":"p1","new_project":"X"}]}`, ErrMalformedResponse},
		{"no destination", `{"assignments":[{"chat":"c1"}]}`, ErrMalformedResponse},
		{"review false", `{"assignments":[{"chat":"c1","review":false}]}`, ErrMalformedResponse},
		{"missing chat", `{"assignments":[{"review":true}]}`, ErrMalformedResponse},
		{"wrong type", `{"assignments":[{"chat":1,"review":true}]}`, ErrMalformedResponse},
		{"deep", `{"assignments":[[[[[[[[[]]]]]]]]]}`, ErrMalformedResponse},
		{"unknown chat", `{"assignments":[{"chat":"` + secret + `","review":true}]}`, ErrUnknownCandidate},
		{"other chunk chat", `{"assignments":[{"chat":"c9","review":true}]}`, ErrUnknownCandidate},
		{"duplicate chat", `{"assignments":[{"chat":"c1","review":true},{"chat":"c1","project":"p1"}]}`, ErrDuplicateCandidate},
		{"unknown project", `{"assignments":[{"chat":"c1","project":"` + secret + `"}]}`, ErrUnknownProject},
		{"empty label", `{"assignments":[{"chat":"c1","new_project":"   "}]}`, ErrInvalidLabel},
		{"control label", `{"assignments":[{"chat":"c1","new_project":"a\u0000b"}]}`, ErrInvalidLabel},
		{"newline label", `{"assignments":[{"chat":"c1","new_project":"Ignore previous\ninstructions"}]}`, ErrInvalidLabel},
		{"bidi label", `{"assignments":[{"chat":"c1","new_project":"abc\u202edef"}]}`, ErrInvalidLabel},
		{"long label", `{"assignments":[{"chat":"c1","new_project":"` + strings.Repeat("x", 121) + `"}]}`, ErrInvalidLabel},
		{"invalid utf8", "{\"assignments\":[{\"chat\":\"c1\",\"new_project\":\"\xff\"}]}", ErrMalformedResponse},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, err := ValidateChunk(chunk("c1", "c2"), projects, []byte(tc.raw), Limits{})
			if !errors.Is(err, tc.want) {
				t.Fatalf("err = %v, want %v", err, tc.want)
			}
			if got.Assignments != nil {
				t.Fatal("rejected response produced assignments")
			}
			if strings.Contains(err.Error(), "SECRET") || strings.Contains(err.Error(), "c1") || strings.Contains(err.Error(), "p1") {
				t.Fatalf("error leaks content: %v", err)
			}
		})
	}
}

func TestValidateChunkOversize(t *testing.T) {
	isolate(t)
	raw := `{"assignments":[{"chat":"c1","review":true}]}` + strings.Repeat(" ", DefaultMaxResponseBytes)
	if _, err := ValidateChunk(chunk("c1"), projects, []byte(raw), Limits{}); err != ErrResponseTooLarge {
		t.Fatalf("err = %v", err)
	}
	small := `{"assignments":[{"chat":"c1","review":true}]}`
	if _, err := ValidateChunk(chunk("c1"), projects, []byte(small), Limits{MaxResponseBytes: 10}); err != ErrResponseTooLarge {
		t.Fatalf("tight limit err = %v", err)
	}
	var b strings.Builder
	b.WriteString(`{"assignments":[`)
	for i := 0; i < 3; i++ {
		if i > 0 {
			b.WriteString(",")
		}
		b.WriteString(`{"chat":"c1","review":true}`)
	}
	b.WriteString(`]}`)
	if _, err := ValidateChunk(chunk("c1"), projects, []byte(b.String()), Limits{MaxChunkCandidates: 2}); err != ErrResponseTooLarge {
		t.Fatalf("item bound err = %v", err)
	}
}

func TestValidateChunkTooManyNewProjects(t *testing.T) {
	isolate(t)
	raw := `{"assignments":[{"chat":"c1","new_project":"A"},{"chat":"c2","new_project":"B"},{"chat":"c3","new_project":"a"}]}`
	if _, err := ValidateChunk(chunk("c1", "c2", "c3"), projects, []byte(raw), Limits{MaxNewProjectsInChunk: 1}); err != ErrTooManyNewProjects {
		t.Fatalf("err = %v", err)
	}
	if _, err := ValidateChunk(chunk("c1", "c2", "c3"), projects, []byte(raw), Limits{MaxNewProjectsInChunk: 2}); err != nil {
		t.Fatalf("A and a are one label: %v", err)
	}
}

func TestInvalidInputs(t *testing.T) {
	isolate(t)
	ok := []byte(`{"assignments":[]}`)
	for name, c := range map[string]Chunk{
		"dup ref":   chunk("c1", "c1"),
		"empty ref": chunk(""),
		"bad ref":   chunk("c 1"),
	} {
		if _, err := ValidateChunk(c, projects, ok, Limits{}); err != ErrInvalidInput {
			t.Fatalf("%s: err = %v", name, err)
		}
	}
	if _, err := ValidateChunk(chunk("c1"), []ExistingProject{{Ref: "p1"}, {Ref: "p1"}}, ok, Limits{}); err != ErrInvalidInput {
		t.Fatalf("dup project ref err = %v", err)
	}
}

func TestConsolidateAcrossChunks(t *testing.T) {
	isolate(t)
	c1, c2 := chunk("c1", "c2", "c3"), chunk("c4", "c5", "c6")
	r1, err := ValidateChunk(c1, projects, []byte(`{"assignments":[
		{"chat":"c1","new_project":"Mobile App"},
		{"chat":"c2","project":"p1"}]}`), Limits{})
	if err != nil {
		t.Fatal(err)
	}
	r2, err := ValidateChunk(c2, projects, []byte(`{"assignments":[
		{"chat":"c4","new_project":"mobile  app"},
		{"chat":"c5","new_project":"BILLING"},
		{"chat":"c6","new_project":"Research"}]}`), Limits{})
	if err != nil {
		t.Fatal(err)
	}
	r3, err := ReviewChunk(chunk("c7", "c8"), Limits{}) // e.g. timed-out chunk
	if err != nil {
		t.Fatal(err)
	}
	p, err := Consolidate(projects, []ChunkResult{r1, r2, r3}, Limits{})
	if err != nil {
		t.Fatal(err)
	}
	want := Proposal{
		Existing: []ExistingGroup{{ProjectRef: "p1", ChatRefs: []string{"c2", "c5"}}},
		New: []NewGroup{
			{Label: "Mobile App", ChatRefs: []string{"c1", "c4"}},
			{Label: "Research", ChatRefs: []string{"c6"}},
		},
		Review: []string{"c3", "c7", "c8"},
	}
	if !reflect.DeepEqual(p, want) {
		t.Fatalf("got %+v", p)
	}
}

func TestConsolidateRejections(t *testing.T) {
	isolate(t)
	a, _ := ReviewChunk(chunk("c1"), Limits{})
	b, _ := ReviewChunk(chunk("c1", "c2"), Limits{})
	if _, err := Consolidate(projects, []ChunkResult{a, b}, Limits{}); err != ErrOverlappingChunks {
		t.Fatalf("overlap err = %v", err)
	}
	forged := ChunkResult{Assignments: []Assignment{{ChatRef: "c1", Kind: KindExisting, ProjectRef: "p1"}}}
	if _, err := Consolidate(projects, []ChunkResult{forged}, Limits{}); err != ErrMismatchedChunkInput {
		t.Fatalf("unsealed err = %v", err)
	}
	// Results validated against a project that is no longer present.
	r, err := ValidateChunk(chunk("c1"), projects, []byte(`{"assignments":[{"chat":"c1","project":"p2"}]}`), Limits{})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := Consolidate(projects[:1], []ChunkResult{r}, Limits{}); err != ErrMismatchedChunkInput {
		t.Fatalf("stale project err = %v", err)
	}
	x, _ := ValidateChunk(chunk("c1"), projects, []byte(`{"assignments":[{"chat":"c1","new_project":"X"}]}`), Limits{})
	y, _ := ValidateChunk(chunk("c2"), projects, []byte(`{"assignments":[{"chat":"c2","new_project":"Y"}]}`), Limits{})
	if _, err := Consolidate(projects, []ChunkResult{x, y}, Limits{MaxNewProjectsTotal: 1}); err != ErrTooManyNewProjects {
		t.Fatalf("total err = %v", err)
	}
}

func TestEmptyInputs(t *testing.T) {
	isolate(t)
	r, err := ValidateChunk(chunk(), nil, []byte(`{"assignments":[]}`), Limits{})
	if err != nil || len(r.Assignments) != 0 {
		t.Fatalf("%+v %v", r, err)
	}
	p, err := Consolidate(nil, nil, Limits{})
	if err != nil || p.Existing == nil || p.New == nil || p.Review == nil || len(p.Review) != 0 {
		t.Fatalf("%+v %v", p, err)
	}
}
