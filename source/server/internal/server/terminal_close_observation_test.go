package server

import (
	"bytes"
	"context"
	"errors"
	"os"
	"reflect"
	"strconv"
	"testing"

	"cercano/source/server/internal/broker"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

func TestObserveTerminalClose(t *testing.T) {
	for _, mode := range []string{"sync", "async", "uncertain", "cleanup-failure"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			entered := make(chan struct{})
			proceed, resume := phase1Barrier()
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
				close(entered)
				if mode != "sync" {
					<-proceed
				}
				if mode == "cleanup-failure" {
					return errors.New("injected cleanup failure")
				}
				return nil
			}
			h.serve(t)
			defer resume()
			req := &pb.ObserveTerminalCloseRequest{Target: h.a.coexistence.controlIdentity(), Owner: wireOwner(h.old)}
			check := func(want pb.TerminalCloseState) {
				t.Helper()
				result, err := h.source.ObserveTerminalClose(h.ctx, req)
				if err != nil || result.GetState() != want {
					t.Fatalf("observe: %v %v; want %v", result, err, want)
				}
			}
			check(terminalNoEvidence)
			if mode == "sync" {
				h.closeTerminal(t)
				check(terminalComplete)
				return
			}
			_, ticket, err := h.a.BeginRetainedWork(h.ctx, h.old, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			h.closeTerminal(t)
			before := h.a.coexistence.admission.Snapshot(h.old)
			check(terminalPending)
			req.Owner.Epoch = "different"
			check(terminalNoEvidence)
			req.Owner.Epoch = h.old.Epoch
			req.Owner.Conversation = "different"
			check(terminalNoEvidence)
			req.Owner.Conversation = h.old.Conversation
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			if after := h.a.coexistence.admission.Snapshot(h.old); !reflect.DeepEqual(before, after) {
				t.Fatalf("observation changed admission: before %+v after %+v", before, after)
			}
			if mode == "uncertain" {
				if err := ticket.PersistenceFailed(); err != nil {
					t.Fatal(err)
				}
				check(terminalBlocked)
				return
			}
			if err := ticket.Complete(); err != nil {
				t.Fatal(err)
			}
			phase1Wait(t, h.ctx, entered, "cleanup")
			h.durable(t, "released", h.old.Host, h.old.Epoch)
			check(terminalPending) // callback still holds lifecycle mutex
			resume()
			h.a.coexistence.mu.Lock()
			h.a.coexistence.mu.Unlock()
			if mode == "cleanup-failure" {
				check(terminalBlocked)
			} else {
				check(terminalComplete)
			}
		})
	}
}

func TestObserveTerminalCloseSelection(t *testing.T) {
	h := newPhase1CloseHarness(t)
	h.serve(t)
	for _, r := range []*pb.ObserveTerminalCloseRequest{
		{Target: h.b.coexistence.controlIdentity(), Owner: wireOwner(h.old)},
		{Target: h.a.coexistence.controlIdentity(), Owner: &pb.LifecycleOwner{Host: "other", Epoch: h.old.Epoch, Conversation: h.old.Conversation}},
		{Target: h.a.coexistence.controlIdentity(), Owner: &pb.LifecycleOwner{Host: h.old.Host, Epoch: h.old.Epoch}},
		{Target: h.a.coexistence.controlIdentity(), Owner: &pb.LifecycleOwner{Host: h.old.Host, Conversation: h.old.Conversation}},
	} {
		if _, err := h.source.ObserveTerminalClose(h.ctx, r); err == nil {
			t.Fatalf("accepted %v", r)
		}
	}
	if _, err := h.a.ObserveTerminalClose(context.Background(), &pb.ObserveTerminalCloseRequest{Target: h.a.coexistence.controlIdentity(), Owner: wireOwner(h.old)}); status.Code(err) != codes.PermissionDenied {
		t.Fatal("missing peer accepted:", err)
	}
}

func TestObserveTerminalCloseEviction(t *testing.T) {
	var h terminalCloseHistory
	old := broker.Owner{Host: "h", Epoch: "e", Conversation: "chat"}
	h.begin(old, nil)
	for i := range len(h.records) {
		o := old
		o.Epoch = strconv.Itoa(i)
		h.begin(o, nil)
	}
	h.update(old, terminalComplete)
	if got := h.observe(old); got != terminalNoEvidence {
		t.Fatal(got)
	}
}

// A pending launch is a sensitive negative control: LifecycleList would consume
// its abort right. Repeated observation must leave that exact receipt usable.
func TestObserveTerminalClosePreservesReceipt(t *testing.T) {
	h := newPhase1CloseHarness(t)
	h.serve(t)
	l := h.a.coexistence
	l.options.ControlAuthorize = func(ctx context.Context) error {
		md, _ := metadata.FromIncomingContext(ctx)
		if got := md.Get("authorization"); len(got) != 1 || got[0] != "fixture" {
			return status.Error(codes.PermissionDenied, "missing fixture credential")
		}
		return nil
	}
	ctx := metadata.AppendToOutgoingContext(h.ctx, "authorization", "fixture")
	r := &pb.LifecycleControlRequest{Target: l.controlIdentity(), Owner: &pb.LifecycleOwner{Conversation: "new-chat"}, LaunchAction: "acquire", LaunchOperation: "test-launch"}
	launch, err := h.source.LifecycleAcquire(ctx, r)
	if err != nil || !launch.GetPending() {
		t.Fatalf("launch: %v %v", launch, err)
	}
	obs := &pb.ObserveTerminalCloseRequest{Target: r.Target, Owner: launch.Owner}
	if _, err := h.source.ObserveTerminalClose(h.ctx, obs); status.Code(err) != codes.PermissionDenied {
		t.Fatalf("unauthenticated loopback: %v", err)
	}
	journal := func() []byte {
		t.Helper()
		b, err := os.ReadFile(l.launchJournal(r.LaunchOperation))
		if err != nil {
			t.Fatal(err)
		}
		return b
	}
	before := journal()
	for range 2 {
		v, err := h.source.ObserveTerminalClose(ctx, obs)
		if err != nil || v.GetState() != terminalNoEvidence {
			t.Fatalf("observe launch: %v %v", v, err)
		}
	}
	if !bytes.Equal(before, journal()) {
		t.Fatal("observation changed launch journal")
	}
	r.Owner, r.LaunchAction = launch.Owner, "abort"
	if _, err = h.source.LifecycleAcquire(ctx, r); err != nil {
		t.Fatalf("receipt no longer usable: %v", err)
	}
}

func TestObserveTerminalCloseLiveEviction(t *testing.T) {
	var history terminalCloseHistory
	admission := broker.NewAdmission("h")
	type pending struct {
		owner  broker.Owner
		ticket *broker.WorkTicket
		drain  *broker.Closure
	}
	var closes []pending
	for i := range 65 {
		owner := broker.Owner{Host: "h", Epoch: "epoch", Conversation: strconv.Itoa(i)}
		if err := admission.RegisterOwner(owner); err != nil {
			t.Fatal(err)
		}
		if _, err := admission.AttachTerminal(owner, "pane"); err != nil {
			t.Fatal(err)
		}
		ticket, err := admission.AdmitWork(owner, broker.PersistenceWork)
		if err != nil {
			t.Fatal(err)
		}
		drain, err := admission.DrainTerminal(owner, "pane")
		if err != nil {
			t.Fatal(err)
		}
		history.begin(owner, drain)
		closes = append(closes, pending{owner, ticket, drain})
	}
	for _, c := range closes {
		if got := history.observe(c.owner); got != terminalPending {
			t.Fatalf("live %v: %v", c.owner, got)
		}
	}
	for _, c := range closes {
		if err := c.ticket.Complete(); err != nil {
			t.Fatal(err)
		}
		history.update(c.owner, terminalPending)
		if err := c.drain.Relinquished(); err != nil {
			t.Fatal(err)
		}
		if got := history.observe(c.owner); got != terminalPending {
			t.Fatalf("cleanup %v: %v", c.owner, got)
		}
		history.update(c.owner, terminalComplete)
	}
	if len(history.live) != 0 {
		t.Fatal("settled closes retained as live")
	}
	for _, c := range closes[1:] {
		if got := history.observe(c.owner); got != terminalComplete {
			t.Fatalf("recent %v: %v", c.owner, got)
		}
	}
	if got := history.observe(closes[0].owner); got != terminalNoEvidence {
		t.Fatalf("historical eviction: %v", got)
	}
}
