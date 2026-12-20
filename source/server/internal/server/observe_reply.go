package server

import (
	"time"

	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

const viewerLifetimeHeader = "cercano-viewer-lifetime"

// ObserveReply runs behind the host stream authenticator. Unlike AttachConversation
// it must never enter terminal enrollment, launch observation, or turn admission.
func (s *Server) ObserveReply(req *proto.AttachConversationRequest, stream proto.Agent_ObserveReplyServer) error {
	ctx := stream.Context()
	id := req.GetConversationId()
	owner, viewer, err := ParseTerminalBinding(ctx, id)
	if err != nil {
		return err
	}
	if len(metadata.ValueFromIncomingContext(ctx, "cercano-takeover-terminal")) != 0 {
		return status.Error(codes.InvalidArgument, "viewer cannot request takeover")
	}
	l := s.coexistence
	if l == nil || s.turnBroker == nil {
		return status.Error(codes.FailedPrecondition, "reply observation unavailable")
	}
	denied := status.Error(codes.PermissionDenied, "active terminal on retained owner required")
	current := func() bool {
		l.mu.Lock()
		defer l.mu.Unlock()
		return l.currentAndAdmissibleLocked(owner) && l.owners[id].UsableFor(l.store)
	}
	if !current() {
		return denied
	}
	end, lifetime := l.admission.ReplyViewerLifetime(owner, viewer)
	if end == nil {
		return denied
	}
	// Continuity only narrows existing viewer admission; omission is supported
	// for clients that do not track the lifetime.
	md, _ := metadata.FromIncomingContext(ctx)
	if values, present := md[viewerLifetimeHeader]; present && (len(values) != 1 || values[0] != lifetime) {
		return status.Error(codes.PermissionDenied, "viewer lifetime mismatch")
	}
	select {
	case <-end:
		return denied
	default:
	}
	if err := stream.SendHeader(metadata.Pairs(viewerLifetimeHeader, lifetime)); err != nil {
		return err
	}
	changes, detach := s.turnBroker.Observe(id)
	defer detach()
	// Capability invalidation can precede admission teardown.
	check := time.NewTicker(time.Second)
	defer check.Stop()
	epoch, gen, seq := req.GetAfterTurnEpoch(), req.GetAfterTurnGeneration(), req.GetAfterEventSequence()
	for {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-end:
			return denied
		case <-check.C:
			if !current() {
				return denied
			}
			continue
		case <-changes:
		}
		for {
			page := s.turnBroker.ReplayPage(id, epoch, gen, seq)
			if len(page) == 0 {
				break
			}
			for _, ev := range page {
				epoch, gen, seq = ev.TurnEpoch, ev.TurnGeneration, ev.EventSequence
				select {
				case <-ctx.Done():
					return ctx.Err()
				case <-end:
					return denied
				default:
				}
				// Construct fresh envelopes: the ordinary attachment mapping includes
				// private payloads, persisted IDs and final result metadata.
				msg := &proto.StreamProcessResponse{TurnEpoch: epoch, TurnGeneration: gen, EventSequence: seq}
				switch ev.Kind {
				case runner.EventToken:
					msg.Payload = &proto.StreamProcessResponse_TokenDelta{TokenDelta: &proto.TokenDelta{Content: ev.Text}}
				case runner.EventDone, runner.EventReplyBoundary:
					msg.Payload = &proto.StreamProcessResponse_FinalResponse{FinalResponse: &proto.ProcessRequestResponse{}}
				default:
					continue
				}
				if !current() {
					return denied
				}
				select {
				case <-end:
					return denied
				default:
				}
				if s.turnBroker.IsCurrent(id, gen) {
					if err := stream.Send(msg); err != nil {
						return err
					}
				}
			}
		}
	}
}
