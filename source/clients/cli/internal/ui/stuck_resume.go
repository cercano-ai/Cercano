package ui

import (
	"context"
	"fmt"
	"time"

	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	protobuf "google.golang.org/protobuf/proto"
)

// stuckHostBusy matches the lifecycle admission gate's bare retained-work
// refusal — broker.ErrAdmissionBusy on the server ("retained sessions or work
// prevent transition", code Unknown). Only the destination itself produces
// this raw refusal: a cross-host stuck source classifies into an
// OriginalRecovery offer instead. So a raw match means the destination holds
// the conversation with work that cannot drain, and the CLI must offer the
// escape hatch.
func stuckHostBusy(err error) bool {
	st := status.Convert(err)
	return st.Code() == codes.Unknown && st.Message() == "retained sessions or work prevent transition"
}

// stuckResumeOffer is the same-host retained-work escape hatch. The server
// cannot offer anything here — a host never offers to terminate itself — so
// the client offers to relaunch a fresh host of the same build and rerun the
// reopen on it. The stuck host then becomes a foreign source and the standard
// cross-host recovery offer ("terminate the old host and recover") applies.
//
// When stuck is set, destination is instead the fresh host an earlier accepted
// relaunch already started. The offer then asks to use it for this conversation
// and launches nothing.
type stuckResumeOffer struct {
	destination  DevHostSelection
	conversation string
	stuck        string
}

func (o *stuckResumeOffer) Error() string {
	return "conversation stuck on its current host; relaunch-and-recover consent required"
}

// stuckRelaunch records an accepted relaunch. This CLI stays attached to the
// stuck host until recovery completes, so a retry after a declined or failed
// stop step still needs to know that the fresh host may make the request.
type stuckRelaunch struct {
	stuck, fresh, conversation string
}

// requester returns the identity that asks destination to reopen conversation.
// A host never offers its own termination, so the fresh host asks in place of
// the stuck one. This only obtains an offer; stopping still needs new consent.
func (r stuckRelaunch) requester(attached *proto.LifecycleIdentity, destination DevHostSelection, conversation string) *proto.LifecycleIdentity {
	if r.stuck != "" && r.stuck == attached.GetHost() && r.fresh == destination.Identity.GetHost() && r.conversation == conversation {
		return destination.Identity
	}
	return attached
}

// needsConsent reports whether destination refused conversation only because the
// attached stuck host asked, while the relaunch was accepted for another one.
// The refusal carries no typed detail, so its exact text is matched; accepting
// the resulting offer only repeats the request, which the server decides again.
func (r stuckRelaunch) needsConsent(err error, attached *proto.LifecycleIdentity, destination DevHostSelection, conversation string) bool {
	st := status.Convert(err)
	return st.Code() == codes.FailedPrecondition && st.Message() == "authenticated source and selected destination required" &&
		r.stuck != "" && r.stuck == attached.GetHost() && r.fresh == destination.Identity.GetHost() && r.conversation != conversation
}

// freshHost returns the destination the accepted offer named: the running fresh
// host if it is still the published one, otherwise a newly launched instance.
func (o *stuckResumeOffer) freshHost(ctx context.Context) (DevHostSelection, error) {
	if o.stuck == "" {
		path, err := selectFreshInstance(ctx, o.destination)
		if err != nil {
			return DevHostSelection{}, err
		}
		return ReadDevHostSelection(path)
	}
	latest, err := latestResumeSelection(o.destination)
	if err != nil {
		return latest, err
	}
	if !protobuf.Equal(latest.Identity, o.destination.Identity) || latest.Endpoint != o.destination.Endpoint || latest.TokenFile != o.destination.TokenFile {
		return latest, fmt.Errorf("fresh host changed; reopen the conversation for a new offer")
	}
	return latest, nil
}

// offerStuckResume shows the relaunch consent. Acceptance is single-use: it
// launches a separate instance, or uses the one already running (the old host
// and its conversations stay untouched), and reruns the reopen on the fresh destination, delivering either
// the standard recovery offer or a completed reopen.
func (m Model) offerStuckResume(offer *stuckResumeOffer) (tea.Model, tea.Cmd) {
	client, parent, gen := m.agent, m.convID, m.taskSubscriptionGeneration
	decline := func(m Model) (Model, tea.Cmd) { m.pendingConfirm = nil; return m, nil }
	title := "Relaunch a fresh host and force-recover this conversation?"
	details := []string{
		fmt.Sprintf("Conversation %s: the selected host %s still holds it with retained work that cannot finish, so the reopen was refused.", offer.conversation, offer.destination.Identity.GetHost()),
		"A fresh host of the same build starts beside the stuck one. The stuck host keeps running with all its other conversations and work untouched. The reopen then reruns on the fresh host, which offers to terminate the stuck host and recover this conversation onto it. That termination step will also interrupt this CLI's own session on the stuck host, including in-flight work; committed history is preserved.",
		"Consent is single-use for this conversation and the fresh destination. No host is stopped by this step.",
	}
	hints := "y: relaunch fresh host and continue · n/esc/enter: cancel"
	stuck := offer.stuck
	if stuck == "" {
		stuck = offer.destination.Identity.GetHost()
	} else {
		title = "Use the running fresh host to force-recover this conversation?"
		details = []string{
			fmt.Sprintf("Conversation %s: your earlier relaunch consent covered a different conversation. The stuck host is %s; the fresh host already running is %s.", offer.conversation, stuck, offer.destination.Identity.GetHost()),
			"No other host starts. The reopen reruns on the fresh host, which offers to terminate the host still holding this conversation and recover it. That termination would interrupt all work on the old host, including this CLI's own session if it is there; committed history is preserved.",
			"Consent is single-use for this conversation and that fresh host. No host is stopped by this step.",
		}
		hints = "y: use fresh host and continue · n/esc/enter: cancel"
	}
	m.enqueueConfirmation(&confirmRequest{title: title, details: details, hints: hints, extras: map[string]func(Model) (Model, tea.Cmd){"enter": decline}, onNo: decline, onYes: func(m Model) (Model, tea.Cmd) {
		m.pendingConfirm = nil
		if m.agent != client || m.convID != parent || m.taskSubscriptionGeneration != gen || m.devHost == nil || m.devHost.busy {
			return m, nil
		}
		m.devHost.busy = true
		return m, func() tea.Msg {
			ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
			defer cancel()
			result := devHostResult{action: "reopen", fenced: true, origin: client, originID: parent, generation: gen}
			fresh, err := offer.freshHost(ctx)
			if err != nil {
				result.err = err
				return result
			}
			result.relaunch = &stuckRelaunch{stuck: stuck, fresh: fresh.Identity.GetHost(), conversation: offer.conversation}
			// The fresh host makes this request. A host never offers its own
			// termination, so naming the stuck host would refuse the offer. The
			// accepted consent already covers this CLI's session on that host.
			s, err := reopenDevHost(ctx, fresh, offer.conversation)
			if err != nil {
				if recovery, ok := err.(*forcedResumeOffer); ok {
					// The fresh destination produced the standard recovery
					// offer; pin its confirmation to the fresh destination.
					recovery.latest = true
					result.err = recovery
					return result
				}
				result.err = err
				return result
			}
			result.selection = &s
			result.client, result.err = s.Dial(ctx)
			return result
		}
	}})
	m.refreshViewport()
	return m, nil
}
