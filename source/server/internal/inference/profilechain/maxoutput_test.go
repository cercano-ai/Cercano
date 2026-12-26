package profilechain

import (
	"cercano/source/server/internal/modelmetadata"
	"testing"
)

type maxOutputEvidenceFixture struct {
	accountingProfileFixture
	maxOutput int
}

func (p *maxOutputEvidenceFixture) ModelEvidence(string) modelmetadata.Evidence {
	return modelmetadata.Evidence{MaxOutputTokens: p.maxOutput}
}

// The route the tool loop sees must report the provider's positively known
// output cap, so lengthStopRetryCap can retry an empty length-stopped reply at
// a larger cap. Absent evidence stays unknown and fails closed.
func TestRouteCarriesKnownMaxOutputTokens(t *testing.T) {
	for _, tc := range []struct {
		name     string
		evidence int
		want     int
		known    bool
	}{
		{"known output cap is attached", 32000, 32000, true},
		{"absent evidence stays unknown", 0, 0, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			p := &routeProvider{Provider: &maxOutputEvidenceFixture{maxOutput: tc.evidence}}
			route := p.TargetFor("claude-fable-5-2", "")
			if route.MaxOutputTokens != tc.want || route.MaxOutputTokensKnown != tc.known {
				t.Fatalf("route output cap = %d/%v, want %d/%v", route.MaxOutputTokens, route.MaxOutputTokensKnown, tc.want, tc.known)
			}
			if cap, known := route.SupportedOutputCap(); cap != tc.want || known != tc.known {
				t.Fatalf("SupportedOutputCap = %d/%v, want %d/%v", cap, known, tc.want, tc.known)
			}
		})
	}
}
