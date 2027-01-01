package server

import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/pkg/proto"
)

// overlayLiveProfiles replaces the saved profile of listed chats with the live
// one, so the list agrees with GetSessionProfile. Unlike that call it is
// read-only: listing a chat never restores its profile.
func (s *Server) overlayLiveProfiles(listed []*proto.Conversation) {
	if s.profileBroker == nil {
		return
	}
	for _, c := range listed {
		if live := s.profileBroker.ActiveName(c.GetId()); live != agent.DefaultProfileName && s.vouchesForProfile(c.GetId()) {
			c.SessionProfile = live
		}
	}
}

// vouchesForProfile reports whether this process runs the chat. A chat-bound
// host can keep a profile in memory for a chat it has since released.
func (s *Server) vouchesForProfile(id string) bool {
	l, err := s.lifecycle()
	if err != nil {
		return true // not chat-bound: this agent runs every chat
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.owners[id] != nil
}
