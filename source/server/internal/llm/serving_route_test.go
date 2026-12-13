package llm

import "testing"

// The serving route's output-cap metadata is a production contract, covered
// here separately from the agent fixture tests that consume it: a cap is
// known only from a positive, output-specific source — never derived from
// the context window and never a default per-turn budget — and degenerate
// combinations fail closed as unknown.
func TestServingRoute_SupportedOutputCap(t *testing.T) {
	cases := []struct {
		name  string
		route *ServingRoute
		want  int
		known bool
	}{
		{name: "nil route is unknown", route: nil},
		{name: "zero route is unknown", route: &ServingRoute{}},
		{
			name:  "positive output-specific cap is known",
			route: &ServingRoute{Model: "known-cap-model", MaxOutputTokens: 8192, MaxOutputTokensKnown: true},
			want:  8192,
			known: true,
		},
		{
			name:  "positive cap without the known flag is unknown",
			route: &ServingRoute{MaxOutputTokens: 8192},
		},
		{
			name:  "known flag with zero cap is unknown",
			route: &ServingRoute{MaxOutputTokensKnown: true},
		},
		{
			name:  "known flag with negative cap is unknown",
			route: &ServingRoute{MaxOutputTokens: -1, MaxOutputTokensKnown: true},
		},
		{
			name:  "context window alone is never an output cap",
			route: &ServingRoute{ContextWindow: 16384, ContextWindowKnown: true},
		},
		{
			name:  "window does not launder an unflagged cap",
			route: &ServingRoute{ContextWindow: 16384, ContextWindowKnown: true, MaxOutputTokens: 8192},
		},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got, known := tc.route.SupportedOutputCap()
			if known != tc.known || got != tc.want {
				t.Errorf("SupportedOutputCap() = (%d, %v), want (%d, %v)", got, known, tc.want, tc.known)
			}
		})
	}
}
