package taskrun

import (
	"errors"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestSuiteDiagnostic(t *testing.T) {
	for _, tc := range []struct {
		output  string
		outcome suiteOutcome
		detail  string
	}{
		{"--- FAIL: TestWidget (0.01s)\nFAIL\twidget\n", suiteFailed, "TestWidget (0.01s)"},
		{"No Go packages discovered in source/server\n", suiteNoTests, "No Go packages discovered in source/server"},
		{"Missing required race packages: ['pkg']\n", suiteSetup, "Required race-test packages are missing"},
		{"Suite setup: Could not discover Go packages in source/server\n", suiteSetup, "Could not discover Go packages in source/server"},
		{"Suite check: Server build failed\n", suiteFailed, "Server build failed"},
		{"unclassified output\n", suiteFailed, "exit status 2"},
	} {
		t.Run(tc.detail, func(t *testing.T) {
			log, err := os.CreateTemp(t.TempDir(), "suite-*.log")
			if err != nil {
				t.Fatal(err)
			}
			defer log.Close()
			if _, err := log.WriteString(tc.output); err != nil {
				t.Fatal(err)
			}
			if outcome, detail := suiteDiagnostic(log, "exit status 2"); outcome != tc.outcome || detail != tc.detail {
				t.Fatalf("got %q, %q; want %q, %q", outcome, detail, tc.outcome, tc.detail)
			}
		})
	}
}

func TestSuiteSetupNotice(t *testing.T) {
	l := landing{common: filepath.Join(t.TempDir(), "Widget (2)#"), project: "Widget", sha: "0123456789abcdef", trunk: "release"}
	if err := os.MkdirAll(l.path(""), 0700); err != nil {
		t.Fatal(err)
	}
	failure := l.setupFailure("Could not prepare verification", errors.New("full setup diagnostic")).(*suiteFailure)
	notice := failure.Error()
	want := "**Change landed on release; Full suite failed during setup.**\n\nWidget (01234567): Could not prepare verification"
	if !strings.HasPrefix(notice, want) || strings.Contains(notice, "full setup diagnostic") {
		t.Fatal(notice)
	}
	_, target, _ := strings.Cut(notice, "[View test log](<")
	target, _, _ = strings.Cut(target, ">)")
	u, err := url.Parse(target)
	if err != nil || u.Scheme != "file" || u.Path != failure.log {
		t.Fatalf("bad log URL: %q (%v)", target, err)
	}
	b, err := os.ReadFile(failure.log)
	if err != nil || string(b) != "full setup diagnostic\n" {
		t.Fatalf("setup log: %q (%v)", b, err)
	}
}
