package broker

import (
	"context"
	"strings"
	"testing"
	"time"

	pb "cercano/source/computeruse/gen/development"
)

func incompatiblePeers(t *testing.T) map[string]*pb.DevelopmentIdentity {
	unknown := development(t)
	unknown.FingerprintFormat = "unknown-secret-format"
	mismatch := development(t)
	mismatch.SourceBundleSha256 = strings.Repeat("0", 64)
	missingDigest := development(t)
	missingDigest.SourceBundleSha256 = ""
	return map[string]*pb.DevelopmentIdentity{"missing": nil, "empty": {}, "unknown": unknown, "mismatch": mismatch, "missing-digest": missingDigest}
}

func TestDevelopmentAdmissionPreservesClientAndCapacity(t *testing.T) {
	c, a, _ := setup(t, func(context.Context, Request) ([]byte, error) { return []byte("private payload"), nil }, 4, time.Minute)
	c.limits.Attachments = 2
	if st, err := c.Dispatch(context.Background(), admit(t, c, a, 1)); st != Observed || err != nil {
		t.Fatal(st, err)
	}
	next := c.next
	for name, peer := range incompatiblePeers(t) {
		t.Run(name, func(t *testing.T) {
			for i := 0; i < 3; i++ {
				got, err := c.Attach(id(2), trusted(), peer)
				if got != nil || err != ErrIncompatible {
					t.Fatal("expected static incompatibility", err)
				}
			}
			if len(c.attachments) != 1 || c.next != next || c.activeAttachments != 1 || c.operations != 1 {
				t.Fatal("rejection changed accounting")
			}
			if st, err := c.Status(a, id(1)); st != Observed || err != nil {
				t.Fatal(st, err)
			}
			if data, err := c.Fetch(a, id(1)); string(data) != "private payload" || err != nil {
				t.Fatal("existing payload unavailable", err)
			}
		})
	}
	peer := development(t)
	peer.BuildIdentity = "different build label"
	b, err := c.Attach(id(2), trusted(), peer)
	if err != nil || b == nil {
		t.Fatal("next compatible attachment", err)
	}
	// Neither an empty nor a changed build label participates in compatibility.
	c.limits.Attachments = 3
	peer.BuildIdentity = ""
	if _, err = c.Attach(id(3), trusted(), peer); err != nil {
		t.Fatal(err)
	}
	// Compatibility metadata is consumed once, not retained as live authority.
	peer.SourceBundleSha256 = "changed-after-attach"
	if _, _, err = c.Admit(b, id(2), Request{}); err != nil {
		t.Fatal(err)
	}
	// Compatibility never overrides capacity.
	if _, err = c.Attach(id(4), trusted(), development(t)); err != ErrCapacity {
		t.Fatal(err)
	}
}

func TestDevelopmentRejectionDoesNotRefreshIdle(t *testing.T) {
	c, a, clock := withClock(t, func(context.Context, Request) ([]byte, error) { return nil, nil })
	if err := c.Detach(a); err != nil {
		t.Fatal(err)
	}
	quiet(t, c, LifecycleBlockers{HelpersQuiescent: true})
	since, next, count := c.idleSince, c.next, len(c.attachments)
	clock.advance(time.Second - time.Nanosecond)
	for _, peer := range incompatiblePeers(t) {
		if _, err := c.Attach(id(2), trusted(), peer); err != ErrIncompatible {
			t.Fatal(err)
		}
		if !c.idleEligible || c.idleSince != since || c.next != next || len(c.attachments) != count || c.activeAttachments != 0 {
			t.Fatal("rejection changed idle or capacity")
		}
	}
	drainWant(t, c, false)
	clock.advance(time.Nanosecond)
	drainWant(t, c, true)
}

func TestMatchingDevelopmentMetadataDoesNotAuthorize(t *testing.T) {
	c, _, _ := setup(t, func(context.Context, Request) ([]byte, error) { t.Fatal("denied backend dispatched"); return nil, nil }, 4, time.Minute)
	denied := trusted()
	denied.in.OperationApproved = false
	a, err := c.Attach(id(2), denied, development(t))
	if err != nil {
		t.Fatal(err)
	}
	if ticket, _, err := c.Admit(a, id(1), Request{}); ticket != nil || err != ErrDenied {
		t.Fatal("matching fingerprint rescued denial", err)
	}
}
