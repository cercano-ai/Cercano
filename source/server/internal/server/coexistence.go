package server

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"sort"
	"sync"
	"time"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/failurelog"
	pb "cercano/source/server/pkg/proto"
)

// CoexistenceOptions enables only the lifecycle control surface, not normal RPC
// handling. StorePath must be an explicitly prepared fixture. Build and Host are
// immutable identities, not endpoints. CloseParticipation MUST only release this
// client's runtime participation, never Shutdown, StopAll, or restart a backend.
type CoexistenceOptions struct {
	StorePath, Build, Host string
	// Controls remain disabled unless startup explicitly supplies authenticated authorization and peer dialing.
	ControlAuthorize func(context.Context) error
	// RecoveryGuard proves the exact historical host absent and excludes relaunch
	// until its returned release function is called. Nil disables recovery.
	RecoveryGuard func(context.Context, string) (func(), error)
	// RecoverySource is optional: absent a qualified containment adapter, fail closed.
	RecoverySource RecoverySourcePreparation
	// ResolveSource selects only the exact owner from trusted local records; ControlDial authenticates that exact identity, not merely its endpoint.
	ResolveSource func(context.Context, string) (*pb.LifecycleIdentity, string, error)
	// RecoverySelection supplies private-record CLI credentials, never journal hints.
	RecoveryResolveSource func(context.Context, string) (*pb.LifecycleIdentity, string, error)
	RecoverySelection     func(context.Context, string) (*pb.LifecycleRecoverySelection, error)
	ControlDial           func(context.Context, string, *pb.LifecycleIdentity) (*grpc.ClientConn, error)
	Contract              conversation.CoexistenceDeclaration
	CloseParticipation    func(context.Context) error
	// Reload is a read-only legacy reload hook, called under the lifecycle lock
	// before registration. It must not schedule owned completion; use StageReload
	// when pending outcomes need admission tickets.
	Reload func(context.Context, conversation.Store, *conversation.Ownership) error
	// StageReload reads durable state before registration; its continuation reserves
	// pending work after registration, outside mu, under the same host ticket.
	StageReload func(context.Context, conversation.Store, *conversation.Ownership) (func(context.Context) error, error)
	// Cleanup finishes source callbacks after durable relinquishment and unlock.
	Cleanup func(context.Context, broker.Owner) error
}

type coexistenceLifecycle struct {
	terminalCloses       terminalCloseHistory
	observationMu        sync.Mutex
	observations         int
	recoveryObservations int
	launches             map[string]*pb.LifecycleControlRequest
	mu                   sync.Mutex
	resumeGateMu         sync.Mutex // protects only the keyed gate registry
	resumeGates          map[string]*resumeGate
	recoveryOffersMu     sync.Mutex
	recoveryOffers       map[string]*containedRecoveryConsent // guarded by recoveryOffersMu; immutable after publication
	retireMu             sync.Mutex
	retireDone           chan struct{}
	retired              chan struct{}
	retireErr            error
	storeCloseOnce       sync.Once
	storeCloseErr        error
	options              CoexistenceOptions
	store                conversation.Store
	admission            *broker.Admission
	owners               map[string]*conversation.Ownership
	incoming             map[broker.IncomingHandover]*IncomingAcceptance
	ready                map[broker.Owner]bool
	acquisitionStage     map[broker.Owner]string // diagnostic only; guarded by mu
	closures             map[broker.Owner]*relinquishReservation
	forced               map[broker.Owner]bool
	terminalConnections  map[*terminalConnection]bool // guarded by mu
	terminalLifetimes    map[broker.Owner]bool        // authenticated connection observed; guarded by mu

	// nil uses directory Sync; testable publication boundary.
	resumeJournalSync func(*os.File) error
}

// NewCoexistenceServer constructs a lifecycle-only server. Do not serve ordinary
// requests with it until every work path supplies admission tickets/capabilities.
func NewCoexistenceServer(ctx context.Context, o CoexistenceOptions) (*Server, error) {
	if o.Build == "" || o.Host == "" || o.CloseParticipation == nil || (o.Reload == nil && o.StageReload == nil) {
		return nil, fmt.Errorf("build, exact host, reload and safe participation hook required")
	}
	path, err := filepath.Abs(o.StorePath)
	if err != nil {
		return nil, err
	}
	o.StorePath = path
	store, err := conversation.OpenCoexistence(ctx, o.StorePath, o.Contract)
	if err != nil {
		return nil, err
	}
	s := &Server{coexistence: &coexistenceLifecycle{options: o, store: store, retired: make(chan struct{}), admission: broker.NewAdmission(o.Host), owners: make(map[string]*conversation.Ownership), ready: make(map[broker.Owner]bool), incoming: make(map[broker.IncomingHandover]*IncomingAcceptance)}}
	s.installLifecycleDiagnostics()
	return s, nil
}

// installLifecycleDiagnostics binds both diagnostic paths to the server that
// owns the final service graph. Call during construction/attachment only, before
// admission; rebind on transfer so callbacks no longer capture the lifecycle shell.
// Delivery and counter reads are nonblocking, including under lifecycle locks.
func (s *Server) installLifecycleDiagnostics() {
	if s.failureLog != nil {
		s.coexistence.admission.SetDiagnosticDeliveryReader(s.failureLog)
	} else {
		s.coexistence.admission.SetDiagnosticDeliveryReader(nil)
	}
	s.coexistence.admission.SetDiagnosticObserver(func(e broker.DiagnosticEvent) {
		if s.failureLog != nil {
			s.failureLog.LogDiagnostic("lifecycle.ticket_uncertainty", failurelog.Event{"diagnostic": e})
		}
	})
}

func (s *Server) lifecycle() (*coexistenceLifecycle, error) {
	if s.coexistence == nil {
		return nil, fmt.Errorf("coexistence lifecycle not enabled")
	}
	return s.coexistence, nil
}
func ownerOf(o *conversation.Ownership) broker.Owner {
	return broker.Owner{Conversation: o.ConversationID(), Host: o.HostInstance(), Epoch: o.Epoch()}
}

// Retain is explicit resume/acquisition, never a reconnect operation.
func (s *Server) Retain(ctx context.Context, id string) (broker.Owner, error) {
	l, e := s.lifecycle()
	if e != nil {
		return broker.Owner{}, e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.acquire(ctx, id, nil)
}
func (l *coexistenceLifecycle) acquire(ctx context.Context, id string, accepted *IncomingAcceptance) (broker.Owner, error) {
	return l.acquireInitialized(ctx, id, accepted, nil)
}

// initialize creates a fresh owned row before reload; rollover needs its linked
// row and handoff in one transaction rather than the default empty row.
func (l *coexistenceLifecycle) acquireInitialized(ctx context.Context, id string, accepted *IncomingAcceptance, initialize func(context.Context, *conversation.Ownership) error) (broker.Owner, error) {
	return l.acquireUsing(ctx, id, accepted, initialize, nil)
}

// acquireFreshInitialized is the normal acquireInitialized lifecycle restricted
// to a genuinely new ID: the claim refuses any existing chat row or ownership
// record, so an existing chat is never acquired or re-owned.
func (l *coexistenceLifecycle) acquireFreshInitialized(ctx context.Context, id string, initialize func(context.Context, *conversation.Ownership) error) (broker.Owner, error) {
	return l.acquireUsing(ctx, id, nil, initialize, func() (*conversation.Ownership, error) {
		return conversation.AcquireFreshOwnership(ctx, l.store, id, l.options.Host)
	})
}

func (l *coexistenceLifecycle) acquireUsing(ctx context.Context, id string, accepted *IncomingAcceptance, initialize func(context.Context, *conversation.Ownership) error, recover func() (*conversation.Ownership, error)) (broker.Owner, error) {
	if l.owners[id] != nil {
		return broker.Owner{}, broker.ErrAdmissionBusy
	}
	t, e := l.admission.AdmitHostWork(broker.PersistenceWork)
	if e != nil {
		return broker.Owner{}, e
	}
	var o *conversation.Ownership
	if recover != nil {
		o, e = recover()
	} else if accepted == nil {
		o, e = conversation.AcquireOwnership(ctx, l.store, id, l.options.Host)
	} else {
		if accepted.claimedEpoch != "" {
			epoch, err := l.verifiedHandoverResult(ctx, accepted)
			if err != nil {
				e = err
			} else {
				e = &conversation.HandoverAlreadyClaimed{Epoch: epoch}
			}
		} else {
			o, e = conversation.ClaimHandoverFrom(ctx, l.store, id, l.options.Host, accepted.h.HandoverID, accepted.h.SourceHost, accepted.h.SourceEpoch)
			if e == nil {
				accepted.claimedEpoch = o.Epoch()
			}
		}
	}
	if o != nil {
		l.owners[id] = o
		if l.acquisitionStage == nil {
			l.acquisitionStage = make(map[broker.Owner]string)
		}
		l.acquisitionStage[ownerOf(o)] = "ownership_commit"
	}
	if e != nil {
		if o != nil {
			_ = t.PersistenceFailed(broker.CauseOwnershipCommit)
		} else {
			_ = t.Complete()
		}
		return broker.Owner{}, e
	}
	identity := ownerOf(o)
	if l.acquisitionStage == nil {
		l.acquisitionStage = make(map[broker.Owner]string)
	}
	l.acquisitionStage[identity] = "conversation_creation"
	ctx = conversation.WithOwnership(ctx, o)
	// Production development acquisition explicitly creates a new row under
	// its exact capability, before reload or dependent writes. Fixture and
	// handover paths retain their existing semantics. A failed write remains
	// unresolved and must not be reported as a completed acquisition.
	if initialize != nil {
		if e = initialize(ctx, o); e != nil {
			if errors.Is(e, errFreshAbandoned) {
				// The initializer proved nothing was written and durably
				// removed this fresh record; no authority remains.
				delete(l.owners, id)
				delete(l.acquisitionStage, identity)
				_ = t.Complete()
				return broker.Owner{}, e
			}
			_ = t.PersistenceFailed(broker.CauseConversationCreation)
			return broker.Owner{}, fmt.Errorf("acquired but conversation creation unresolved: %w", e)
		}
	} else if accepted == nil && l.options.Contract == conversation.DevelopmentCoexistenceDeclaration() {
		if e = l.store.EnsureConversation(ctx, id, "", ""); e != nil {
			_ = t.PersistenceFailed(broker.CauseConversationCreation)
			return broker.Owner{}, fmt.Errorf("acquired but conversation creation unresolved: %w", e)
		}
	}
	l.acquisitionStage[identity] = "reload"
	var schedule func(context.Context) error
	if l.options.StageReload != nil {
		schedule, e = l.options.StageReload(ctx, l.store, o)
	} else {
		e = l.options.Reload(ctx, l.store, o)
	}
	if e != nil {
		_ = t.PersistenceFailed(broker.CauseReload)
		return broker.Owner{}, fmt.Errorf("acquired but reload unresolved: %w", e)
	}
	l.acquisitionStage[identity] = "register_owner"
	if accepted == nil {
		e = l.admission.RegisterOwner(identity)
	} else {
		e = l.admission.AcquiredIncoming(accepted.h, identity)
	}
	if e != nil {
		_ = t.PersistenceFailed(broker.CauseOwnerRegistration)
		return broker.Owner{}, e
	}
	if schedule != nil {
		l.acquisitionStage[identity] = "pending_scheduling"
		l.mu.Unlock()
		e = schedule(ctx)
		l.mu.Lock()
		if e != nil {
			_ = t.PersistenceFailed(broker.CauseScheduling)
			return broker.Owner{}, fmt.Errorf("acquired but pending scheduling unresolved: %w", e)
		}
	}
	delete(l.acquisitionStage, identity)
	l.ready[identity] = true
	_ = t.Complete()
	return identity, nil
}

func (s *Server) ListRetained() ([]broker.Owner, error) {
	l, e := s.lifecycle()
	if e != nil {
		return nil, e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	out := make([]broker.Owner, 0, len(l.owners))
	for _, o := range l.owners {
		if err := l.observeLaunchLocked(ownerOf(o)); err != nil {
			return nil, err
		}
		out = append(out, ownerOf(o))
	}
	sort.Slice(out, func(i, j int) bool { return out[i].Conversation < out[j].Conversation })
	return out, nil
}

// currentAndAdmissibleLocked distinguishes an initialized ownership capability
// from one that can accept reconnects. Caller holds l.mu; CheckRetained takes
// the admission lock and checks the exact epoch without reopening admission.
// This is a point-in-time check, not a reservation for subsequent work.
func (l *coexistenceLifecycle) currentAndAdmissibleLocked(o broker.Owner) bool {
	cap := l.owners[o.Conversation]
	if cap == nil || ownerOf(cap) != o || !l.ready[o] {
		return false
	}
	_, _, open := l.admission.CheckRetained(o)
	return open
}

// readyOwnedLocked binds a readiness response to both the durable row and the
// usable capability at this destination. A historical receipt is not authority.
func (l *coexistenceLifecycle) readyOwnedLocked(owner broker.Owner, v conversation.OwnershipState) bool {
	return v.State == "owned" && owner.Host == l.options.Host && v.Owner == owner.Host && v.Epoch == owner.Epoch &&
		l.owners[owner.Conversation].UsableFor(l.store) && l.currentAndAdmissibleLocked(owner)
}

// AttachRetained never acquires, launches, or resumes. Detach the returned handle
// for transport cleanup; ownership survives disconnect.
func (s *Server) AttachRetained(o broker.Owner) (*broker.Attachment, error) {
	l, e := s.lifecycle()
	if e != nil {
		return nil, e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if !l.ready[o] {
		return nil, broker.ErrAdmissionBusy
	}
	if e := l.observeLaunchLocked(o); e != nil {
		return nil, e
	}
	return l.admission.AttachOwner(o)
}
func (s *Server) AdmitRetainedWork(o broker.Owner, k broker.WorkKind) (*broker.WorkTicket, error) {
	l, e := s.lifecycle()
	if e != nil {
		return nil, e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if !l.ready[o] {
		return nil, broker.ErrAdmissionBusy
	}
	if e := l.observeLaunchLocked(o); e != nil {
		return nil, e
	}
	return l.admission.AdmitWork(o, k)
}

// IncomingAcceptance is an opaque in-process proof of exact destination
// participation. Future transport wiring must authenticate an equivalent receipt;
// a caller-supplied tuple alone is not proof. It cannot be canceled on timeout.
type IncomingAcceptance struct {
	destination *coexistenceLifecycle
	sourceBuild string
	receipt     string
	// claimedEpoch is authority recorded only after a source-qualified durable claim,
	// never from acceptance or an unqualified historical result. Guarded by l.mu.
	claimedEpoch string
	h            broker.IncomingHandover
}

func (s *Server) AcceptIncoming(source broker.Owner, id string, peerBuild string, contract conversation.CoexistenceDeclaration) (*IncomingAcceptance, error) {
	l, e := s.lifecycle()
	if e != nil {
		return nil, e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if peerBuild == "" || contract != l.options.Contract || source.Host == l.options.Host {
		return nil, fmt.Errorf("incompatible or identical peer")
	}
	h := broker.IncomingHandover{Conversation: source.Conversation, SourceHost: source.Host, SourceEpoch: source.Epoch, HandoverID: id, DestinationHost: l.options.Host}
	var token [32]byte
	if _, e = rand.Read(token[:]); e != nil {
		return nil, e
	}
	if e = l.admission.AcceptIncoming(h); e != nil {
		return nil, e
	}
	if a := l.incoming[h]; a != nil {
		if a.sourceBuild != peerBuild {
			return nil, broker.ErrAdmissionStale
		}
		return a, nil
	}
	a := &IncomingAcceptance{receipt: hex.EncodeToString(token[:]), destination: l, sourceBuild: peerBuild, h: h}
	l.incoming[h] = a
	return a, nil
}
func (s *Server) ReleaseRetained(ctx context.Context, o broker.Owner, requester *broker.Attachment) error {
	return s.relinquish(ctx, o, requester, nil)
}

// HandoverRetained reports only pending reservation, never destination success.
func (s *Server) HandoverRetained(ctx context.Context, o broker.Owner, requester *broker.Attachment, a *IncomingAcceptance) error {
	if a == nil {
		return fmt.Errorf("preaccepted destination required")
	}
	return s.relinquish(ctx, o, requester, a)
}
func (s *Server) relinquish(ctx context.Context, o broker.Owner, requester *broker.Attachment, a *IncomingAcceptance) error {
	l, e := s.lifecycle()
	if e != nil {
		return e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	cap := l.owners[o.Conversation]
	if cap == nil || ownerOf(cap) != o {
		return broker.ErrAdmissionStale
	}
	if a != nil && (a.destination == nil || a.destination.options.StorePath != l.options.StorePath || a.sourceBuild != l.options.Build || a.destination.options.Contract != l.options.Contract || a.h.SourceHost != o.Host || a.h.SourceEpoch != o.Epoch || a.h.Conversation != o.Conversation) {
		return broker.ErrAdmissionStale
	}
	var h *broker.IncomingHandover
	if a != nil {
		h = &a.h
	}
	pending, err := s.relinquishLocked(ctx, o, requester, nil, h)
	if err != nil {
		return err
	}
	// The non-terminal path commits synchronously under this lock; a pending
	// deferral is exclusive to terminal release.
	if pending {
		return broker.ErrAdmissionStale
	}
	return nil
}

type relinquishReservation struct {
	intentionalQuit bool
	control         *outgoingControl
	closure         *broker.Closure
	ticket          *broker.WorkTicket
}

func (l *coexistenceLifecycle) reserveRelinquishLocked(o broker.Owner, requester *broker.Attachment, terminal *string) (*relinquishReservation, error) {
	if !l.ready[o] {
		return nil, broker.ErrAdmissionBusy
	}
	cap := l.owners[o.Conversation]
	if cap == nil || ownerOf(cap) != o {
		return nil, broker.ErrAdmissionStale
	}
	t, e := l.admission.AdmitHostWork(broker.PersistenceWork)
	if e != nil {
		return nil, e
	}
	var c *broker.Closure
	if terminal != nil {
		c, e = l.admission.CloseTerminal(o, *terminal)
	} else {
		c, e = l.admission.CloseOwner(o, requester)
	}
	if e != nil {
		_ = t.Complete()
		return nil, e
	}
	r := &relinquishReservation{closure: c, ticket: t}
	if l.closures == nil {
		l.closures = make(map[broker.Owner]*relinquishReservation)
	}
	l.closures[o] = r
	return r, nil
}
func (s *Server) relinquishLocked(ctx context.Context, o broker.Owner, requester *broker.Attachment, terminal *string, h *broker.IncomingHandover) (pending bool, err error) {
	l := s.coexistence
	// Terminal release is session closure, not a quiescent handover or an
	// administrative release. Retain the exact owner and host ticket until all
	// accepted work (including descendants and persistence) has drained.
	if terminal != nil && *terminal != "" && h == nil {
		// Draining closes the chat to every client, so a run started in its own
		// chat could then never be answered. The client only disconnects.
		if s.newChats.running(o) {
			return false, status.Error(codes.FailedPrecondition, "an approved plan is still running in this chat; it keeps running after you disconnect")
		}
		if !l.ready[o] {
			return false, broker.ErrAdmissionBusy
		}
		cap := l.owners[o.Conversation]
		if cap == nil || ownerOf(cap) != o {
			return false, broker.ErrAdmissionStale
		}
		ticket, err := l.admission.AdmitHostWork(broker.PersistenceWork)
		if err != nil {
			return false, err
		}
		closure, err := l.admission.DrainTerminal(o, *terminal)
		if err != nil {
			_ = ticket.Complete()
			return false, err
		}
		l.terminalCloses.begin(o, closure)
		// Stop only this epoch's background compactions. Runs still in
		// writeback keep their tickets in the drain until their in-flight
		// write attempts are recorded; runs quit before writeback (waiting or
		// in inference, including a provider stuck returning a result) settle
		// immediately so the drain is not held hostage by a stuck provider.
		if p := s.preparedScheduling; p != nil && p.compaction != nil {
			p.compaction.CancelOwned(o)
		}
		// Sticky persistence blockers (the failure latch and scoped unknown
		// writes) have no live-host reconciler: without explicit settlement a
		// drain containing either never completes, the deferred release commit
		// never runs, and the conversation silently stays owned until the
		// host dies. Settling accepts the blockers as final-but-unresolved;
		// it never claims the writes resolved.
		if counts, serr := closure.SettleForRelease(); serr == nil && counts.Tickets > 0 {
			log.Printf("[release] settled %d closure-transition latch(es) before drain for conversation=%s host=%s", counts.Tickets, o.Conversation, o.Host)
		}

		r := &relinquishReservation{closure: closure, ticket: ticket, intentionalQuit: true}
		if l.closures == nil {
			l.closures = make(map[broker.Owner]*relinquishReservation)
		}
		l.closures[o] = r
		commit := func(ctx context.Context) error {
			// From here the drain has joined. Observe pending across durable
			// release, unlock, cleanup and host-ticket completion.
			l.terminalCloses.update(o, terminalPending)
			err := l.commitRelinquishLocked(ctx, o, r, nil)
			if err != nil {
				l.terminalCloses.update(o, terminalBlocked)
			} else {
				l.terminalCloses.update(o, terminalComplete)
			}
			return err
		}
		if closure.Drained() {
			return false, commit(ctx)
		}
		if st, serr := closure.Status(); serr == nil {
			log.Printf("[release] commit deferred: %d work item(s) still draining (uncertain=%d, unknown writes=%d) for conversation=%s host=%s", st.Tickets, st.UncertainTickets, st.UnknownWrites, o.Conversation, o.Host)
		}
		err = closure.WhenDrained(func() {
			l.mu.Lock()
			defer l.mu.Unlock()
			log.Printf("[release] drain completed for conversation=%s host=%s; committing deferred release", o.Conversation, o.Host)
			// The request/transport lifetime must not cancel retained writeback.
			// commitRelinquishLocked retains unresolved blockers on every failure.
			if err := commit(context.Background()); err != nil {
				log.Printf("[release] deferred commit failed for conversation=%s host=%s: %v", o.Conversation, o.Host, err)
				s.logLifecycleRefusalLocked(l, &pb.LifecycleControlRequest{Owner: wireOwner(o)}, "terminal_release", "source", "commit", "async_terminal_drain", err)
			}
		})
		if err != nil {
			l.terminalCloses.update(o, terminalBlocked)
			return false, err
		}
		// Producers that are still finishing can latch new sticky blockers
		// after the release was accepted. Settle them on a bounded watch so
		// the deferred commit converges instead of waiting forever.
		go s.watchTerminalDrain(o, closure)
		return true, nil
	}
	r, e := l.reserveRelinquishLocked(o, requester, terminal)
	if e != nil {
		return false, e
	}
	return false, l.commitRelinquishLocked(ctx, o, r, h)
}

// watchTerminalDrain settles sticky persistence blockers latched by producers
// that are still finishing after a terminal release was accepted, so the
// deferred durable commit can converge. It stops when the closure settles,
// completes, is replaced, or the bounded window elapses; ordinary draining work
// is never touched.
func (s *Server) watchTerminalDrain(o broker.Owner, closure *broker.Closure) {
	for i := 0; i < 300; i++ { // bounded: 30s at 100ms
		if closure.Drained() {
			return
		}
		counts, err := closure.SettleForRelease()
		if err != nil {
			return // closure completed, released, or replaced
		}
		if counts.Tickets > 0 {
			log.Printf("[release] settled %d late closure-transition latch(es) during drain for conversation=%s host=%s", counts.Tickets, o.Conversation, o.Host)
		}
		// A task accepted before the close may park on a committed safe pause
		// before or while the drain is pending. Such an executor cannot
		// progress without a session client, and its live admission ticket
		// otherwise holds the drain open forever — the deferred release never
		// commits, the conversation stays owned until the host dies, and every
		// reopen is refused. Release parked executors asynchronously (never
		// under l.mu: the manager lock can be held by a producer in an
		// in-flight write). The durable pause survives; a later review turn
		// re-offers its pending request.
		s.releaseParkedWork(o)
		time.Sleep(100 * time.Millisecond)
	}
}
func (l *coexistenceLifecycle) commitRelinquishLocked(ctx context.Context, o broker.Owner, r *relinquishReservation, h *broker.IncomingHandover) error {
	if r == nil || l.closures[o] != r {
		return broker.ErrAdmissionStale
	}
	cap := l.owners[o.Conversation]
	if cap == nil || ownerOf(cap) != o {
		return broker.ErrAdmissionStale
	}
	c, t := r.closure, r.ticket
	var e error
	if h == nil {
		e = cap.Release(ctx)
	} else {
		e = cap.ReserveHandover(ctx, h.DestinationHost, h.HandoverID)
	}
	// Conservatively leave closure and ticket unresolved on ANY persistence/unlock
	// error. No automatic reopen, unlock, timeout reassignment or recovery.
	if e != nil {
		_ = t.PersistenceFailed(broker.CauseRelinquish)
		return e
	}
	if e = c.Relinquished(); e != nil {
		_ = t.PersistenceFailed(broker.CauseClosure)
		return e
	}
	delete(l.owners, o.Conversation)
	delete(l.ready, o)
	delete(l.terminalLifetimes, o)
	if r.control == nil {
		delete(l.closures, o)
	} // Controls retain the exact result for explicit lost-response retries.
	if l.options.Cleanup != nil {
		if e = l.options.Cleanup(ctx, o); e != nil {
			_ = t.PersistenceFailed(broker.CauseCleanup)
			return e
		}
	}
	return t.Complete()
}
func (s *Server) ClaimIncoming(ctx context.Context, a *IncomingAcceptance) (broker.Owner, error) {
	l, e := s.lifecycle()
	if e != nil {
		return broker.Owner{}, e
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if a == nil || a.destination != l || l.incoming[a.h] != a {
		return broker.Owner{}, broker.ErrAdmissionStale
	}
	if o := l.owners[a.h.Conversation]; o != nil {
		epoch, err := conversation.HandoverResult(ctx, l.store, a.h.Conversation, l.options.Host, a.h.HandoverID)
		if err != nil {
			return broker.Owner{}, err
		}
		return broker.Owner{}, &conversation.HandoverAlreadyClaimed{Epoch: epoch}
	}
	return l.acquire(ctx, a.h.Conversation, a)
}

// RetireCoexistence is a readiness reservation, NOT a shutdown probe. Hook errors
// leave admission retired/closed and are surfaced; normal Shutdown is never used.
func (s *Server) RetireCoexistence(ctx context.Context) error {
	ctx, cancel := context.WithTimeout(ctx, 100*time.Millisecond)
	defer cancel()
	l, e := s.lifecycle()
	if e != nil {
		return e
	}
	l.retireMu.Lock()
	if l.retireDone == nil {
		if e = l.admission.Retire(); e != nil {
			l.retireMu.Unlock()
			return e
		}
		l.retireDone = make(chan struct{})
		go func() {
			// Caller cancellation bounds observation, never the retained cleanup.
			err := s.closeTaskManagerContext(context.Background())
			err = errors.Join(err, l.options.CloseParticipation(context.Background()))
			l.retireErr = errors.Join(err, s.CloseCoexistenceStore())
			if l.retireErr == nil {
				close(l.retired)
			}
			// Publish the notification before any observer can return success.
			close(l.retireDone)
		}()
	}
	done := l.retireDone
	l.retireMu.Unlock()
	select {
	case <-done:
		return l.retireErr
	default:
	}
	select {
	case <-done:
		return l.retireErr
	case <-ctx.Done():
		return ctx.Err()
	}
}

// CoexistenceRetired notifies the transport owner only after successful retained
// retirement, never on a busy reservation, observer timeout, or disposal error.
// The owner must drain active RPC responses before closing its transport.
// A server without coexistence returns nil (no retirement notification).
func (s *Server) CoexistenceRetired() <-chan struct{} {
	if s.coexistence == nil {
		return nil
	}
	return s.coexistence.retired
}

// CloseCoexistenceStore is the single disposal owner for the borrowed prepared
// store. Call only after callbacks and RPCs drain; retirement shares this owner.
func (s *Server) CloseCoexistenceStore() error {
	l, err := s.lifecycle()
	if err != nil {
		return err
	}
	l.storeCloseOnce.Do(func() { l.storeCloseErr = l.store.Close() })
	return l.storeCloseErr
}

// A durable handover receipt lacks original-source columns. Only a retained
// source-qualified claim can bind it to the full authenticated acceptance.
// Unknown historic provenance is deliberately refused (no schema migration).
func (l *coexistenceLifecycle) verifiedHandoverResult(ctx context.Context, a *IncomingAcceptance) (string, error) {
	if a.claimedEpoch == "" {
		return "", staleHandoverResult()
	}
	epoch, err := conversation.HandoverResult(ctx, l.store, a.h.Conversation, a.h.DestinationHost, a.h.HandoverID)
	if err != nil {
		return "", err
	}
	if epoch != a.claimedEpoch {
		return "", staleHandoverResult()
	}
	return epoch, nil
}

func staleHandoverResult() error {
	return status.Error(codes.FailedPrecondition, "exact existing transfer state required")
}
