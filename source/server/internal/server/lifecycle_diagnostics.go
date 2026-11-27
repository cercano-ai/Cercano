package server

import (
	"context"
	"errors"
	"os"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/failurelog"
	"cercano/source/server/internal/usage"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/status"
)

// lifecycleBlockers is local, observational accounting, not an ownership check
// against the store. There is deliberately no RPC and no receipt observation.
type lifecycleBlockers struct {
	Owner            broker.Owner
	Known            bool
	Ready            bool
	Reason           string
	AcquisitionStage string
	Admission        broker.AdmissionSnapshot
}

// snapshotBlockers requires an exact capability identity. Lock ordering matches
// lifecycle operations: lifecycle mu then the admission leaf lock. No I/O, hooks,
// receipt observation, or state updates are performed here.
func (l *coexistenceLifecycle) snapshotBlockers(o broker.Owner) lifecycleBlockers {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.snapshotBlockersLocked(o)
}
func (l *coexistenceLifecycle) snapshotBlockersLocked(o broker.Owner) lifecycleBlockers {
	out := lifecycleBlockers{Owner: o, Reason: "unknown_or_mismatched_owner"}
	cap := l.owners[o.Conversation]
	if cap == nil || ownerOf(cap) != o {
		return out
	}
	out.Known = true
	out.Ready = l.ready[o]
	out.AcquisitionStage = l.acquisitionStage[o]
	out.Admission = l.admission.Snapshot(o)
	switch {
	case !out.Ready:
		out.Reason = "acquisition_unresolved"
	case out.Admission.Retired:
		out.Reason = "host_retired"
	case !out.Admission.Retained:
		out.Reason = "admission_owner_missing"
	case out.Admission.Closed:
		out.Reason = "admission_closed"
	case len(out.Admission.Work) > 0:
		out.Reason = "session_work"
	case out.Admission.Attachments > 0:
		out.Reason = "attachments"
	case len(out.Admission.HostWork) > 0:
		out.Reason = "host_work"
	default:
		out.Reason = "ready"
	}
	return out
}

func (s *Server) logLifecycleResumeRefusal(l *coexistenceLifecycle, r *pb.LifecycleControlRequest, stage, check string, err error) {
	s.logLifecycleRefusal(l, r, "resume", "destination", stage, check, err)
}

func (s *Server) logLifecycleRefusal(l *coexistenceLifecycle, r *pb.LifecycleControlRequest, operation, side, stage, check string, err error) {
	if l != nil {
		l.mu.Lock()
		defer l.mu.Unlock()
	}
	s.logLifecycleRefusalLocked(l, r, operation, side, stage, check, err)
}

// Caller holds l.mu, so asynchronous release reports the exact failed snapshot.
func (s *Server) logLifecycleRefusalLocked(l *coexistenceLifecycle, r *pb.LifecycleControlRequest, operation, side, stage, check string, err error) {
	if s.failureLog == nil {
		return
	}
	kind := classifyResumeRPCError(err)
	switch {
	case errors.Is(err, broker.ErrAdmissionBusy):
		kind = "admission_busy"
	case errors.Is(err, broker.ErrAdmissionStale):
		kind = "admission_stale"
	}
	fields := failurelog.Event{"scope": "lifecycle", "operation": operation, "side": side, "stage": stage, "check": check, "grpc_code": status.Code(err).String(), "error_kind": kind, "pid": os.Getpid()}
	// l is non-nil only after exact target selection and authentication succeeded.
	// Do not log even caller-supplied identifiers on a denied control request.
	if l != nil {
		requested := controlOwner(r)
		if requested.Host == "" && requested.Epoch == "" {
			if cap := l.owners[requested.Conversation]; cap != nil {
				requested = ownerOf(cap)
			}
		}
		snapshot := l.snapshotBlockersLocked(requested)
		fields["conversation_id"] = requested.Conversation
		fields["host_id"] = l.options.Host
		fields["handover_id"] = r.GetHandoverId()
		fields["blockers"] = snapshot
	}
	// Raw errors, endpoints, store paths, receipts, and request bodies are never logged.
	s.failureLog.LogDiagnostic("lifecycle.resume_refused", fields)
}

// persistenceDiagnosticMetadata contains only admitted identity and optional operation
// attribution. An operation may span multiple tickets; it is not a ticket ID.
type persistenceDiagnosticMetadata struct {
	owner       broker.Owner
	operationID string
}

// Read the immutable admitted identity, never the lifecycle's current owner.
func persistenceMetadata(ctx context.Context) persistenceDiagnosticMetadata {
	a, _ := ctx.Value(preparedTaskAuthorityKey{}).(preparedTaskAuthority)
	attribution, _ := usage.AttributionFromContext(ctx)
	return persistenceDiagnosticMetadata{owner: a.owner, operationID: attribution.OperationID}
}

// logPersistenceFailure accepts fixed internal origins and narrow typed metadata,
// never errors or arbitrary fields. It takes no lifecycle locks: write observers
// can run while those locks are held.
func (s *Server) logPersistenceFailure(origin string, metadata persistenceDiagnosticMetadata) {
	if s != nil && s.failureLog != nil {
		fields := failurelog.Event{"scope": "lifecycle", "origin": origin, "work_kind": "persistence"}
		if metadata.owner != (broker.Owner{}) {
			fields["conversation_id"] = metadata.owner.Conversation
			fields["host_id"] = metadata.owner.Host
			fields["ownership_epoch"] = metadata.owner.Epoch
		}
		if metadata.operationID != "" {
			fields["operation_id"] = metadata.operationID
		}
		s.failureLog.LogDiagnostic("lifecycle.persistence_retained", fields)
	}
}
