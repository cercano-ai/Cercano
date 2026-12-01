package server

import "testing"

// Sample the same scoped snapshot a newly attached client receives.
func checkLiveNotice(t *testing.T, s *Server, owner, kind string, want bool) {
	t.Helper()
	ch, detach := s.inputRequests.subscribe(owner)
	defer detach()
	state := <-ch
	count := 0
	for _, request := range state.Opened {
		if request.Kind == kind {
			count++
		}
	}
	if (want && count != 1) || (!want && count != 0) {
		t.Errorf("%s: got %d open %s notices, want open=%t", owner, count, kind, want)
	}
}
