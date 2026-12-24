package llamacompat

import (
	"crypto/sha256"
	"encoding/hex"
	"os"
	"regexp"
	"strings"
	"testing"
)

func sha256Hex(b []byte) string {
	sum := sha256.Sum256(b)
	return hex.EncodeToString(sum[:])
}

// The gate is generated from a byte-exact copy of the pinned llama.cpp
// build's src/llama-arch.cpp, vendored at testdata/llama-arch-1.2.0.cpp
// (llama.cpp commit 7b923e60af99239b876f33c192b736623ab573cf — the shipped
// Homebrew 1.2.0 bottle build). These tests make drift impossible: the map
// in arch.go must equal the table's loadable architectures, and the fixture
// must be the exact file it claims to be.

const fixturePath = "testdata/llama-arch-1.2.0.cpp"

// fixtureSHA256 pins the vendored snapshot; if the pinned llama.cpp build
// ever bumps, this changes along with the fixture and the regenerated map.
const fixtureSHA256 = "7accfd5caea1f624fc89035b4c595f241760f39d9926c7a3241e8aafafe68665"

// excludedArches are LLM_ARCH_NAMES entries that are not loadable
// architectures for llama-server, so they must never appear in the gate.
var excludedArches = map[string]string{
	"clip":      "dummy arch, only used by llama-quantize",
	"(unknown)": "sentinel value, not an architecture",
}

var archEntryRE = regexp.MustCompile(`\{\s*LLM_ARCH_[A-Z0-9_]+,\s*"([^"]+)"`)

// tableArches parses the fixture's LLM_ARCH_NAMES map and returns the
// loadable architecture names (excluding the documented dummies).
func tableArches(t *testing.T) map[string]bool {
	t.Helper()
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("reading %s: %v", fixturePath, err)
	}
	start := strings.Index(string(raw), "LLM_ARCH_NAMES = {")
	end := strings.Index(string(raw), "};")
	if start < 0 || end < 0 || end < start {
		t.Fatalf("%s: LLM_ARCH_NAMES map not found or unterminated", fixturePath)
	}
	out := map[string]bool{}
	for _, m := range archEntryRE.FindAllStringSubmatch(string(raw)[start:end], -1) {
		name := m[1]
		if _, excluded := excludedArches[name]; excluded {
			continue
		}
		if out[name] {
			t.Fatalf("%s: duplicate architecture name %q", fixturePath, name)
		}
		out[name] = true
	}
	if len(out) == 0 {
		t.Fatalf("%s: parsed no architecture entries — parser rot?", fixturePath)
	}
	return out
}

func TestFixtureIsThePinnedSnapshot(t *testing.T) {
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("reading %s: %v", fixturePath, err)
	}
	if got := sha256Hex(raw); got != fixtureSHA256 {
		t.Errorf("fixture sha256 = %s, want %s (the vendored snapshot changed — regenerate and update this pin)", got, fixtureSHA256)
	}
}

func TestSupportedArchesMatchPinnedTable(t *testing.T) {
	want := tableArches(t)
	got := map[string]bool{}
	for arch := range supportedArches {
		got[arch] = true
	}
	for arch := range want {
		if !got[arch] {
			t.Errorf("arch %q is loadable by the pinned build but missing from the gate (run scripts/gen_llamacompat.py)", arch)
		}
	}
	for arch := range got {
		if !want[arch] {
			t.Errorf("arch %q is in the gate but NOT loadable by the pinned build — it would download models that fail at load (run scripts/gen_llamacompat.py)", arch)
		}
	}
}

func TestRegressionGuards(t *testing.T) {
	// Buckets from the 1.2.0 audit, kept as explicit documentation:
	// mistral/mixtral were in the old hand-maintained gate but are absent
	// from 1.2.0's table (retired) — the gate used to promise support the
	// binary lacks. nemochonk landed upstream after the 1.2.0 tag, so the
	// pinned build cannot load it; it stays gated until the next vendor
	// bump regenerates from a newer table.
	for _, arch := range []string{"mistral", "mixtral", "nemochonk", "aion", "quark"} {
		if Supported(arch) {
			t.Errorf("Supported(%q) = true, want false (not loadable by the pinned 1.2.0 build)", arch)
		}
	}
	// The 1.2.0 additions that motivated the generated gate.
	for _, arch := range []string{"qwen3next", "qwen35", "qwen35moe", "gpt-oss", "mistral3", "qwen3vl", "modern-bert", "nomic-bert-moe"} {
		if !Supported(arch) {
			t.Errorf("Supported(%q) = false, want true (loadable by the pinned 1.2.0 build)", arch)
		}
	}
}
