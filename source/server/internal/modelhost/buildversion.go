package modelhost

import "strings"

// Build versions are git-describe style strings such as "0.30.0-51-g802f9a2ec":
// a release triple, the distance from that release and the commit. A bare
// `go build` reports "dev", which no comparison may order.

// parseBuildVersion parses a build version into its release triple and the
// distance from that release. ok is true only when s matches
// `<base>-<digits>-g<hex>`; anything else ("dev", empty text, UUIDs) is not
// ordered against other versions.
func parseBuildVersion(s string) (base [3]int, distance int, ok bool) {
	tag, rest, found := strings.Cut(s, "-")
	if !found {
		return [3]int{}, 0, false
	}
	dist, commit, found := strings.Cut(rest, "-")
	if !found || len(commit) < 2 || commit[0] != 'g' || !isLowerHex(commit[1:]) {
		return [3]int{}, 0, false
	}
	parts := strings.Split(tag, ".")
	if len(parts) != 3 {
		return [3]int{}, 0, false
	}
	for i, part := range parts {
		n, good := parseUint(part)
		if !good {
			return [3]int{}, 0, false
		}
		base[i] = n
	}
	d, good := parseUint(dist)
	if !good {
		return [3]int{}, 0, false
	}
	return base, d, true
}

// buildOlderThan compares a host build version with the client's. ordered is
// true only when both versions parse on the same release line (equal triple);
// older then reports host < client. Equal versions and different release
// lines are not older, so the caller keeps the host.
func buildOlderThan(hostVer, clientVer string) (older, ordered bool) {
	hostBase, hostDistance, hostOK := parseBuildVersion(hostVer)
	clientBase, clientDistance, clientOK := parseBuildVersion(clientVer)
	if !hostOK || !clientOK || hostBase != clientBase {
		return false, false
	}
	return hostDistance < clientDistance, true
}

// isLowerHex reports whether s is a non-empty string of 0-9a-f.
func isLowerHex(s string) bool {
	if s == "" {
		return false
	}
	for _, r := range s {
		if !(r >= '0' && r <= '9' || r >= 'a' && r <= 'f') {
			return false
		}
	}
	return true
}

// parseUint parses a non-empty string of digits; a sign is not allowed.
func parseUint(s string) (int, bool) {
	if s == "" {
		return 0, false
	}
	n := 0
	for _, r := range s {
		if r < '0' || r > '9' {
			return 0, false
		}
		n = n*10 + int(r-'0')
	}
	return n, true
}
