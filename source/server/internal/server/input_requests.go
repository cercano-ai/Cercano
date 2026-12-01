package server

import (
	"sort"
	"sync"

	"cercano/source/server/pkg/proto"
)

// inputRequests belongs to one server process, not to a turn or a task tab.
// Closed IDs are tombstones: retrying the same tool call cannot reopen one.
type inputRequests struct {
	mu    sync.Mutex
	rooms map[string]*inputRoom
}
type inputRoom struct {
	entries  map[string]*proto.InputRequest
	watchers map[chan *proto.InputRequestState]bool
}

func (h *inputRequests) room(parent string) *inputRoom {
	if h.rooms == nil {
		h.rooms = make(map[string]*inputRoom)
	}
	r := h.rooms[parent]
	if r == nil {
		r = &inputRoom{make(map[string]*proto.InputRequest), make(map[chan *proto.InputRequestState]bool)}
		h.rooms[parent] = r
	}
	return r
}
func (r *inputRoom) publish(s *proto.InputRequestState) {
	for ch := range r.watchers {
		select {
		case ch <- s:
		default: // Slow clients reconnect for a new snapshot instead of silently missing a change.
			delete(r.watchers, ch)
			close(ch)
		}
	}
}
func (h *inputRequests) open(parent, id, source, question, kind string) bool {
	return h.openRequest(parent, &proto.InputRequest{Id: id, Source: source, Question: question, Kind: kind})
}
func (h *inputRequests) openRequest(parent string, v *proto.InputRequest) bool {
	id := v.Id
	if parent == "" || id == "" || v.Question == "" {
		return false
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.room(parent)
	if _, ok := r.entries[id]; ok {
		return false
	}

	r.entries[id] = v
	r.publish(&proto.InputRequestState{ConversationId: parent, Opened: []*proto.InputRequest{v}})
	return true
}
func (h *inputRequests) close(parent, id, kind string) bool {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.rooms[parent]
	if r == nil || r.entries[id] == nil || r.entries[id].Kind != kind {
		return false
	}
	r.entries[id] = nil
	r.publish(&proto.InputRequestState{ConversationId: parent, ClosedId: id})
	return true
}
func (h *inputRequests) subscribe(parent string) (<-chan *proto.InputRequestState, func()) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.room(parent)
	ch := make(chan *proto.InputRequestState, 64)
	r.watchers[ch] = true
	s := &proto.InputRequestState{ConversationId: parent, Snapshot: true}
	for _, v := range r.entries {
		if v != nil {
			s.Opened = append(s.Opened, v)
		}
	}
	sort.Slice(s.Opened, func(i, j int) bool { return s.Opened[i].Id < s.Opened[j].Id })
	ch <- s
	return ch, func() {
		h.mu.Lock()
		defer h.mu.Unlock()
		delete(r.watchers, ch)
		if len(r.entries) == 0 && len(r.watchers) == 0 {
			delete(h.rooms, parent)
		}
	}
}
