package llm

import "testing"

func TestIsRefusal(t *testing.T) {
	cases := []struct {
		stopReason string
		want       bool
	}{
		{"refusal", true},
		{StopReasonRefusal, true},
		{"end_turn", false},
		{"max_tokens", false},
		{"length", false},
		{"", false},
	}
	for _, tc := range cases {
		if got := IsRefusal(tc.stopReason); got != tc.want {
			t.Errorf("IsRefusal(%q) = %v, want %v", tc.stopReason, got, tc.want)
		}
	}
}

// A refusal is content-determined: re-serving the same conversation on another
// provider or retrying the same one repeats the decline (and dodging a safety
// classifier by failover would be wrong even when it worked).
func TestRefusalIsNeitherRetryableNorFailoverable(t *testing.T) {
	if Retryable(ErrRefusal) {
		t.Error("ErrRefusal must not be retryable on the same provider")
	}
	if Failoverable(ErrRefusal, nil) {
		t.Error("ErrRefusal must not fail over to another provider")
	}
}
