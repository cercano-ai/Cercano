package server

import "cercano/source/server/internal/capabilities/builtins"

// Refusals for a request_autonomous_execution call with destination: new_chat.
// Such a request runs only in a new chat; every other outcome starts nothing
// and says why, so the model cannot quietly execute some other way.
var (
	newChatUnavailableMessage = "The user asked to execute the approved plan in a new chat, but this agent cannot start one for it: " +
		"it needs a chat-bound desktop session, an absolute project folder, and a recorded plan approval whose plan files are unchanged " +
		"(and, for Git projects, still match the approved commit). " + builtins.NewChatNotStartedAdvice
	newChatAllowedInPlaceMessage = "The user asked to execute the approved plan in a new chat, and the approval was given in place rather than with Execute in new chat, " +
		"so it was not started here. Ask the user to choose Execute in new chat. " + builtins.NewChatNotStartedAdvice
	newChatDeclinedMessage = "The user declined executing the approved plan in a new chat. " + builtins.NewChatNotStartedAdvice
)
