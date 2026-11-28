package authorization

import (
	"sync"
	"testing"
)

func enabled() Input {
	b := Binding{"cli-profile", "computer-installation"}
	return Input{
		Authority:  Authority{Usable, b, 3, 7},
		Consent:    Consent{Usable, b, "enable-decision", ApprovedDesktop, 3, 7},
		Grant:      Grant{Usable, b, "enable-decision", ApprovedDesktop, 3, 7},
		Runtime:    Runtime{b.Installation, "login-session", "runtime-1"},
		Attachment: Attachment{true, b, "attachment-1", "login-session", "runtime-1", 3, 7},
		Requested:  ApprovedDesktop, LocalPolicy: ApprovedDesktop,
		OS: Readiness{true, ApprovedDesktop}, OperationApproved: true,
	}
}

func TestApprovedBundleAndIntersection(t *testing.T) {
	for requested := Scope(0); requested <= ApprovedDesktop; requested++ {
		for policy := Scope(0); policy <= ApprovedDesktop; policy++ {
			for os := Scope(0); os <= ApprovedDesktop; os++ {
				in := enabled()
				in.Requested = requested
				in.LocalPolicy = policy
				in.OS.Available = os
				if got := Evaluate(in).Allowed; got != requested&policy&os {
					t.Fatalf("intersection %x %x %x = %x", requested, policy, os, got)
				}
			}
		}
	}
}

func TestFailClosed(t *testing.T) {
	tests := map[string]func(*Input){
		"no enrollment":                      func(i *Input) { i.Authority = Authority{} },
		"no consent despite enrollment":      func(i *Input) { i.Consent = Consent{} },
		"no grant despite consent":           func(i *Input) { i.Grant = Grant{} },
		"client substitution":                func(i *Input) { i.Attachment.Binding.Client = "other" },
		"grant client substitution":          func(i *Input) { i.Grant.Binding.Client = "other" },
		"consent client substitution":        func(i *Input) { i.Consent.Binding.Client = "other" },
		"installation substitution":          func(i *Input) { i.Runtime.Installation = "other" },
		"empty client":                       func(i *Input) { i.Authority.Binding.Client = "" },
		"empty installation":                 func(i *Input) { i.Authority.Binding.Installation = "" },
		"no authenticated attachment":        func(i *Input) { i.Attachment.Validated = false },
		"no attachment id":                   func(i *Input) { i.Attachment.ID = "" },
		"session changed":                    func(i *Input) { i.Runtime.Session = "next-session" },
		"no session":                         func(i *Input) { i.Runtime.Session = "" },
		"no incarnation":                     func(i *Input) { i.Runtime.Incarnation = "" },
		"restart stale attachment":           func(i *Input) { i.Runtime.Incarnation = "runtime-2" },
		"revocation before ledger update":    func(i *Input) { i.Authority.GrantGeneration++ },
		"enrollment revoked generation":      func(i *Input) { i.Authority.EnrollmentGeneration++ },
		"stale grant generation":             func(i *Input) { i.Grant.GrantGeneration-- },
		"stale consent generation":           func(i *Input) { i.Consent.GrantGeneration-- },
		"stale attachment generation":        func(i *Input) { i.Attachment.GrantGeneration-- },
		"stale grant enrollment":             func(i *Input) { i.Grant.EnrollmentGeneration-- },
		"stale consent enrollment":           func(i *Input) { i.Consent.EnrollmentGeneration-- },
		"stale attachment enrollment":        func(i *Input) { i.Attachment.EnrollmentGeneration-- },
		"zero enrollment generation":         func(i *Input) { i.Authority.EnrollmentGeneration = 0 },
		"zero grant generation":              func(i *Input) { i.Authority.GrantGeneration = 0 },
		"no decision":                        func(i *Input) { i.Consent.DecisionID = "" },
		"different decision":                 func(i *Input) { i.Grant.ConsentID = "other" },
		"partial consent":                    func(i *Input) { i.Consent.Scopes = ScreenObservation },
		"grant broadened":                    func(i *Input) { i.Grant.Scopes |= 1 << 4 },
		"unknown consent":                    func(i *Input) { i.Consent.Scopes |= 1 << 4 },
		"OS blocked":                         func(i *Input) { i.OS.SessionReady = false },
		"separate operation approval absent": func(i *Input) { i.OperationApproved = false },
	}
	for name, mutate := range tests {
		t.Run(name, func(t *testing.T) {
			in := enabled()
			mutate(&in)
			if Evaluate(in).Allowed != 0 {
				t.Fatal("authorized invalid snapshot")
			}
		})
	}
	for _, state := range []RecordState{Missing, Denied, Revoked, Corrupt, Unavailable, 255} {
		for record := 0; record < 3; record++ {
			in := enabled()
			switch record {
			case 0:
				in.Authority.State = state
			case 1:
				in.Consent.State = state
			case 2:
				in.Grant.State = state
			}
			if Evaluate(in).Allowed != 0 {
				t.Fatalf("record %d state %d allowed", record, state)
			}
		}
	}
	// Includes the first excluded (clipboard/future) bit and every remaining bit.
	for bit := uint(4); bit < 64; bit++ {
		for field := 0; field < 5; field++ {
			in := enabled()
			unknown := Scope(1) << bit
			switch field {
			case 0:
				in.Requested |= unknown
			case 1:
				in.LocalPolicy |= unknown
			case 2:
				in.OS.Available |= unknown
			case 3:
				in.Grant.Scopes |= unknown
			case 4:
				in.Consent.Scopes |= unknown
			}
			if Evaluate(in).Allowed != 0 {
				t.Fatalf("unknown bit %d field %d allowed", bit, field)
			}
		}
	}
}

func TestDurableGrantFreshAttachmentAcrossRuntimeAndSession(t *testing.T) {
	in := enabled()
	grant, consent, authority := in.Grant, in.Consent, in.Authority
	for _, session := range []string{"login-session", "new-login-session"} {
		in.Runtime = Runtime{in.Runtime.Installation, session, "runtime-2"}
		if Evaluate(in).Allowed != 0 {
			t.Fatal("old attachment survived runtime/session change")
		}
		// Trusted caller validates a newly authenticated attachment, not this evaluator.
		in.Attachment.ID = "fresh-attachment"
		in.Attachment.Session = session
		in.Attachment.Incarnation = "runtime-2"
		if Evaluate(in).Allowed != ApprovedDesktop {
			t.Fatal("durable grant did not survive fresh attachment")
		}
		if in.Grant != grant || in.Consent != consent || in.Authority != authority {
			t.Fatal("durable state changed")
		}
		in.Attachment.Incarnation = "runtime-1"
	}
	// OS readiness returning can restore only previously consented capabilities.
	in = enabled()
	in.OS.Available = ScreenObservation
	if Evaluate(in).Allowed != ScreenObservation {
		t.Fatal("OS intersection")
	}
	in.OS.Available = ApprovedDesktop
	if Evaluate(in).Allowed != ApprovedDesktop {
		t.Fatal("approved scope not restored")
	}
	in.OS.Available |= 1 << 4
	if Evaluate(in).Allowed != 0 {
		t.Fatal("new OS capability implicitly authorized")
	}
}

func TestConcurrentPureEvaluation(t *testing.T) {
	in := enabled()
	before := in
	var wg sync.WaitGroup
	for n := 0; n < 32; n++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for j := 0; j < 100; j++ {
				if Evaluate(in).Allowed != ApprovedDesktop {
					t.Error("unexpected denial")
				}
			}
		}()
	}
	wg.Wait()
	if in != before {
		t.Fatal("input mutated")
	}
}
