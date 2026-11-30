package server

import "testing"

func TestInputRequestsProcessScope(t *testing.T) {
	var h inputRequests
	a, end := h.subscribe("main")
	defer end()
	if !(<-a).Snapshot {
		t.Fatal("no initial snapshot")
	}
	h.open("main", "id", "task", "question", "prose")
	b, stop := h.subscribe("main")
	defer stop()
	if !(<-b).Snapshot || (<-a).Opened[0].Question != "question" {
		t.Fatal("snapshot/open")
	}
	if h.close("other", "id", "prose") || h.close("main", "id", "permission") || !h.close("main", "id", "prose") || h.open("main", "id", "task", "retry", "prose") {
		t.Fatal("scope or retry")
	}
	if (<-a).ClosedId != "id" || (<-b).ClosedId != "id" {
		t.Fatal("missed close")
	}
	h.open("main", "second", "task", "new question", "prose")
	var fresh inputRequests
	c, done := fresh.subscribe("main")
	defer done()
	if len((<-c).Opened) != 0 {
		t.Fatal("fresh process not empty")
	}
}
