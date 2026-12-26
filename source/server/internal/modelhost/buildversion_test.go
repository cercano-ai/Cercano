package modelhost

import "testing"

func TestParseBuildVersion(t *testing.T) {
	base, distance, ok := parseBuildVersion("0.30.0-51-g802f9a2ec")
	if !ok || base != [3]int{0, 30, 0} || distance != 51 {
		t.Fatalf("base=%v distance=%d ok=%v", base, distance, ok)
	}
	base, distance, ok = parseBuildVersion("1.2.3-0-gdeadbeef")
	if !ok || base != [3]int{1, 2, 3} || distance != 0 {
		t.Fatalf("base=%v distance=%d ok=%v", base, distance, ok)
	}
	for _, bad := range []string{
		"",
		"dev",
		"0.30.0",
		"0.30.0-51",
		"0.30.0-51-g",
		"0.30.0-51-G802f9a2ec",
		"0.30.0-51-gXYZ",
		"0.30.0-51-g802f9a2ec-dirty",
		"0.30.0-x-gh",
		"0.30.0.0-51-gh",
		"0-30-0-51-gh",
		"v0.30.0-51-g802f9a2ec",
		"8f2c1e40-3c77-4e42-9a3f-7f6a8f2c1e40",
	} {
		if base, distance, ok := parseBuildVersion(bad); ok {
			t.Fatalf("parseBuildVersion(%q) = %v, %d, ok; want not ok", bad, base, distance)
		}
	}
}

func TestBuildOlderThan(t *testing.T) {
	tests := []struct {
		name            string
		host, client    string
		wantOlder       bool
		wantOrdered     bool
	}{
		{"older on one release line", "0.30.0-45-gaaa", "0.30.0-51-gbbb", true, true},
		{"equal", "0.30.0-51-gaaa", "0.30.0-51-gaaa", false, true},
		{"newer on one release line", "0.30.0-51-gaaa", "0.30.0-45-gbbb", false, true},
		{"other release line", "0.29.0-99-gaaa", "0.30.0-0-gbbb", false, false},
		{"host dev", "dev", "0.30.0-51-gbbb", false, false},
		{"client dev", "0.30.0-51-gaaa", "dev", false, false},
		{"host empty", "", "0.30.0-51-gbbb", false, false},
		{"client empty", "0.30.0-51-gaaa", "", false, false},
		{"both unparseable", "dev", "dev", false, false},
	}
	for _, tt := range tests {
		older, ordered := buildOlderThan(tt.host, tt.client)
		if older != tt.wantOlder || ordered != tt.wantOrdered {
			t.Errorf("%s: buildOlderThan(%q, %q) = %v, %v; want %v, %v",
				tt.name, tt.host, tt.client, older, ordered, tt.wantOlder, tt.wantOrdered)
		}
	}
}
