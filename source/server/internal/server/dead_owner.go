package server

import (
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"
	"context"
	"fmt"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"log"
)

// LifecycleRecover runs on the destination. Inspection does not change durable
// state; confirmed recovery repeats death verification and exact epoch checks.
func (s *Server) LifecycleRecover(ctx context.Context, r *pb.LifecycleRecoverRequest) (*pb.LifecycleControlResponse, error) {
	l, err := s.control(ctx, &pb.LifecycleControlRequest{Target: r.GetTarget(), Management: true})
	if err != nil {
		return nil, err
	}
	if r.GetConversation() == "" {
		return nil, status.Error(codes.InvalidArgument, "conversation required")
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	heldState, held := ctx.Value(heldRecoverySource{}).(conversation.OwnershipState)
	if l.options.RecoveryGuard == nil && !held {
		return nil, status.Error(codes.FailedPrecondition, "verified dead-owner recovery unavailable")
	}
	v, err := conversation.ReadOwnership(ctx, l.store, r.Conversation)
	if err != nil {
		return nil, err
	}
	expected := r.GetExpectedOwner()
	if r.Confirm && (expected == nil || expected.Conversation != r.Conversation || expected.Host == "" || expected.Epoch == "") {
		return nil, status.Error(codes.InvalidArgument, "exact expected recovery owner required")
	}
	if r.Confirm && expected != nil && v.Owner == l.options.Host {
		before := conversation.OwnershipState{Owner: expected.Host, Epoch: expected.Epoch, State: "owned"}
		epoch, e := conversation.HandoverResult(ctx, l.store, r.Conversation, l.options.Host, conversation.RecoveryID(r.Conversation, before, l.options.Host))
		owner := broker.Owner{Conversation: r.Conversation, Host: v.Owner, Epoch: v.Epoch}
		if e == nil && epoch == v.Epoch && l.readyOwnedLocked(owner, v) {
			log.Printf("[recovery] idempotent reconfirm conversation=%s epoch=%s", r.Conversation, v.Epoch)
			return &pb.LifecycleControlResponse{Identity: l.controlIdentity(), Owner: wireOwner(owner), Ready: true}, nil
		}
		log.Printf("[recovery] refused conversation=%s owner=%s epoch=%s: recovery outcome not ready", r.Conversation, v.Owner, v.Epoch)
		return nil, status.Error(codes.FailedPrecondition, "recovery outcome not ready; no new epoch acquired")
	}
	if (v.State != "owned" && v.State != "reserved") || v.Owner == l.options.Host {
		log.Printf("[recovery] refused conversation=%s owner=%s epoch=%s state=%s: not an abandoned foreign owner", r.Conversation, v.Owner, v.Epoch, v.State)
		return nil, status.Error(codes.FailedPrecondition, "not an abandoned foreign owner")
	}
	if r.Confirm && (expected == nil || expected.Conversation != r.Conversation || expected.Host != v.Owner || expected.Epoch != v.Epoch) {
		log.Printf("[recovery] refused conversation=%s owner=%s epoch=%s: stale recovery confirmation", r.Conversation, v.Owner, v.Epoch)
		return nil, status.Error(codes.FailedPrecondition, "stale recovery confirmation")
	}
	var release func()
	defer func() {
		if release != nil {
			release()
		}
	}()
	verify := func(ctx context.Context) error {
		if held {
			if heldState != v {
				return status.Error(codes.FailedPrecondition, "held source mismatch")
			}
			return ctx.Err()
		}
		var e error
		release, e = l.options.RecoveryGuard(ctx, v.Owner)
		if e != nil {
			return &recoveryGuardRefusal{cause: e}
		}
		if release == nil {
			return fmt.Errorf("recovery guard omitted exclusion")
		}
		return nil
	}
	if !r.Confirm {
		if err = verify(ctx); err != nil {
			log.Printf("[recovery] inspect refused conversation=%s owner=%s epoch=%s state=%s: %v", r.Conversation, v.Owner, v.Epoch, v.State, err)
			return nil, err
		}
		log.Printf("[recovery] inspect conversation=%s owner=%s epoch=%s state=%s", r.Conversation, v.Owner, v.Epoch, v.State)
		return &pb.LifecycleControlResponse{Identity: l.controlIdentity(), Owner: &pb.LifecycleOwner{Conversation: r.Conversation, Host: v.Owner, Epoch: v.Epoch}}, nil
	}
	log.Printf("[recovery] confirm conversation=%s source_host=%s source_epoch=%s state=%s", r.Conversation, v.Owner, v.Epoch, v.State)
	owner, err := l.acquireUsing(ctx, r.Conversation, nil, nil, func() (*conversation.Ownership, error) {
		return conversation.RecoverDeadOwner(ctx, l.store, r.Conversation, v, l.options.Host, verify)
	})
	if err != nil {
		log.Printf("[recovery] failed conversation=%s source_host=%s source_epoch=%s: %v", r.Conversation, v.Owner, v.Epoch, err)
		return nil, err
	}
	log.Printf("[recovery] recovered conversation=%s source_host=%s new_epoch=%s", r.Conversation, v.Owner, owner.Epoch)
	return &pb.LifecycleControlResponse{Identity: l.controlIdentity(), Owner: &pb.LifecycleOwner{Conversation: owner.Conversation, Host: owner.Host, Epoch: owner.Epoch}, Ready: true}, nil
}

// Keep the local cause available to resume without exposing inspection details
// over RPC or converting every FailedPrecondition into a live-source outcome.
type recoveryGuardRefusal struct{ cause error }

func (e *recoveryGuardRefusal) Error() string { return e.GRPCStatus().Message() }
func (e *recoveryGuardRefusal) Unwrap() error { return e.cause }
func (e *recoveryGuardRefusal) GRPCStatus() *status.Status {
	return status.New(codes.FailedPrecondition, "source death not verified; safe live-owner fencing unavailable")
}
