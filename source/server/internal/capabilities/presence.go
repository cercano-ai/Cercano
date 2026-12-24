package capabilities

// ConvoPresence is implemented by capabilities whose availability in a
// conversation's toolset depends on that conversation's live host state, not
// on static configuration. The agent tool adapter consults it each time a
// turn's tool catalog is rebuilt, so a presence change (for example a child
// pausing with a budget request) takes effect on the next model request of
// the affected conversation without touching any other conversation.
//
// Present must be cheap (in-memory reads only, no store or model work) and
// must fail closed: an unavailable service means absent, not present.
type ConvoPresence interface {
	// Present reports whether the capability belongs in conversationID's
	// toolset right now. The Services container is the same one wired at
	// registry construction; it never derives from model arguments.
	Present(svc Services, conversationID string) bool
}
