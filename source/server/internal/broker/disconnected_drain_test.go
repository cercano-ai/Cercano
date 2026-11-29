package broker

import "testing"

func TestDisconnectedDrainPreservesAcceptedWork(t *testing.T) {
	a, o := fixtureAdmission(t)
	attachment, err := a.AttachTerminal(o, "terminal")
	mustOK(t, err)
	work, err := a.AdmitWork(o, PersistenceWork)
	mustOK(t, err)
	_, err = a.DrainDisconnected(o)
	wantErr(t, err, ErrAttachmentEligibility)
	attachment.Detach()
	stale := o
	stale.Epoch = "stale"
	_, err = a.DrainDisconnected(stale)
	wantErr(t, err, ErrAdmissionStale)
	c, err := a.DrainDisconnected(o)
	mustOK(t, err)
	if c.Drained() {
		t.Fatal("drained with outstanding persistence")
	}
	_, err = a.AttachTerminal(o, "reconnect")
	wantErr(t, err, ErrAdmissionClosed)
	mustOK(t, work.PersistenceFailed(CauseRelinquish))
	wantErr(t, work.Complete(), ErrAdmissionBusy)
	if c.Drained() {
		t.Fatal("unresolved persistence must fence drain")
	}
	mustOK(t, work.ResolvePersistence())
	mustOK(t, work.Complete())
	if !c.Drained() {
		t.Fatal("completed work did not drain")
	}
	mustOK(t, c.Relinquished())
	mustOK(t, a.Retire())
}

func TestDisconnectedDrainAttachRace(t *testing.T) {
	for i := 0; i < 100; i++ {
		a, o := fixtureAdmission(t)
		start := make(chan struct{})
		attached := make(chan error, 1)
		drained := make(chan error, 1)
		go func() { <-start; _, err := a.AttachTerminal(o, "remaining"); attached <- err }()
		go func() { <-start; _, err := a.DrainDisconnected(o); drained <- err }()
		close(start)
		attachErr, drainErr := <-attached, <-drained
		if attachErr == nil {
			wantErr(t, drainErr, ErrAttachmentEligibility)
		} else {
			wantErr(t, attachErr, ErrAdmissionClosed)
			mustOK(t, drainErr)
		}
	}
}

func TestDisconnectedDrainRemainingClient(t *testing.T) {
	a, o := fixtureAdmission(t)
	first, err := a.AttachTerminal(o, "terminal")
	mustOK(t, err)
	second, err := a.AttachTerminal(o, "terminal")
	mustOK(t, err)
	first.Detach()
	_, err = a.DrainDisconnected(o)
	wantErr(t, err, ErrAttachmentEligibility)
	second.Detach()
	c, err := a.DrainDisconnected(o)
	mustOK(t, err)
	mustOK(t, c.Relinquished())
	_, err = a.DrainDisconnected(o)
	wantErr(t, err, ErrAdmissionStale)
}
