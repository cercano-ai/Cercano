package agentclient

import (
	"context"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func TestDiscoverInstalledEntry(t *testing.T) {
	state := t.TempDir()
	t.Setenv("CERCANO_DEVELOPMENT_STATE", state)
	t.Setenv("CERCANO_RUNTIME_ROOT", "")
	check := func(want bool) {
		t.Helper()
		if got, err := DiscoverInstalledEntry(); err != nil || got != want {
			t.Fatalf("DiscoverInstalledEntry() = %v, %v; want %v, nil", got, err, want)
		}
	}
	check(false)
	t.Setenv("CERCANO_RUNTIME_ROOT", filepath.Join(state, "runtime"))
	check(true)
	t.Setenv("CERCANO_RUNTIME_ROOT", "")
	// Discovery must not turn an invalid record into legacy fallback.
	writeInstalledTestFile(t, filepath.Join(state, "runtime-root.json"), "not JSON", 0600)
	check(true)
}

func TestSelectInstalledSessionResolvesPATHSymlinkAndPassesArgs(t *testing.T) {
	bin := installedTestPATH(t)
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	agent := filepath.Join(root, "fake agent")
	state, runtimeRoot := filepath.Join(root, "state dir"), filepath.Join(root, "runtime dir")
	selection := filepath.Join(root, "selection.json")
	writeInstalledTestFile(t, selection, `{}`, 0600)
	t.Setenv("CERCANO_DEVELOPMENT_CONFIG_AUTHORITY", "test authority")
	t.Setenv("TEST_INSTALLED_AGENT", agent)
	t.Setenv("TEST_INSTALLED_STATE", state)
	t.Setenv("TEST_INSTALLED_RUNTIME", runtimeRoot)
	t.Setenv("TEST_INSTALLED_SELECTION", selection)
	writeInstalledTestFile(t, agent, `#!/bin/sh
[ "$0" = "$TEST_INSTALLED_AGENT" ] || { echo 'symlink was not resolved' >&2; exit 41; }
[ "$#" -eq 8 ] && [ "$1" = development-launch ] && [ "$2" = --installed ] &&
[ "$3" = --state ] && [ "$4" = "$TEST_INSTALLED_STATE" ] &&
[ "$5" = --runtime-root ] && [ "$6" = "$TEST_INSTALLED_RUNTIME" ] &&
[ "$7" = --config-authority ] && [ "$8" = 'test authority' ] || { echo 'unexpected arguments' >&2; exit 42; }
printf '%s\n' "$TEST_INSTALLED_SELECTION"
`, 0700)
	if err := os.Symlink(agent, filepath.Join(bin, "cercano")); err != nil {
		t.Fatal(err)
	}

	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	if got, err := SelectInstalledSession(ctx, state, runtimeRoot, false); err != nil || got != selection {
		t.Fatalf("SelectInstalledSession() = %q, %v; want %q, nil", got, err, selection)
	}
}

func TestSelectInstalledSessionRejectsAgentOutput(t *testing.T) {
	for _, tc := range []struct {
		name, script, wantError string
	}{
		{"refusal", "echo 'test admission refused' >&2\nexit 42\n", "(no singleton fallback): exit status 42: test admission refused"},
		{"invalid path", "echo relative.json\n", "invalid session path"},
		{"fixture", "printf '%s\\n' \"$TEST_INSTALLED_SELECTION\"\n", "fixture selection"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			bin := installedTestPATH(t)
			root := t.TempDir()
			selection := filepath.Join(root, "selection.json")
			writeInstalledTestFile(t, selection, `{"Fixture":true}`, 0600)
			t.Setenv("TEST_INSTALLED_SELECTION", selection)
			writeInstalledTestFile(t, filepath.Join(bin, "cercano"), "#!/bin/sh\n"+tc.script, 0700)

			ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
			defer cancel()
			got, err := SelectInstalledSession(ctx, root, root, false)
			if got != "" || err == nil || !strings.Contains(err.Error(), tc.wantError) {
				t.Fatalf("SelectInstalledSession() = %q, %v; want empty path and error containing %q", got, err, tc.wantError)
			}
		})
	}
}

func installedTestPATH(t *testing.T) string {
	t.Helper()
	if runtime.GOOS == "windows" {
		t.Skip("fake installed agent uses /bin/sh")
	}
	bin := t.TempDir()
	t.Setenv("PATH", bin)
	for _, key := range []string{"CERCANO_DEVELOPMENT_STATE", "CERCANO_RUNTIME_ROOT", "CERCANO_CONVERSATIONS_DB", "CERCANO_DEVELOPMENT_CONFIG_AUTHORITY"} {
		t.Setenv(key, "")
	}
	return bin
}

func writeInstalledTestFile(t *testing.T, path, body string, mode os.FileMode) {
	t.Helper()
	if err := os.WriteFile(path, []byte(body), mode); err != nil {
		t.Fatal(err)
	}
}
