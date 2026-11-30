package broker

import pb "cercano/source/computeruse/gen/development"

// ReadinessSource is trusted composition, never a wire-supplied provider. Read
// runs under Core's mutex: it MUST be bounded, nonblocking, memory-only, and must
// not reenter Core. It must not probe OS/backend state or evaluate operation
// approval. Changes affecting authority MUST use ChangeBatch with ALL affected
// attachments (or Change for one); recovery must never revive fenced authority.
// Return values contain no diagnostics; provider errors are discarded.
type ReadinessSource interface {
	ReadReadiness() (pb.ObservationSupport, pb.ObservationAvailability, error)
}

// GetReadiness reads a fresh informational snapshot, not permission, a lease or
// reservation. It changes no operation, payload, capacity or lifecycle state.
func (c *Core) GetReadiness(a *Attachment) (*pb.ObservationReadiness, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.active(a) {
		return nil, ErrDenied
	}
	unknown := &pb.ObservationReadiness{}
	if c.readiness == nil {
		return unknown, nil
	}
	support, availability, err := c.readiness.ReadReadiness()
	if err != nil {
		return unknown, nil
	}
	if support < pb.ObservationSupport_OBSERVATION_SUPPORT_UNSPECIFIED || support > pb.ObservationSupport_OBSERVATION_SUPPORT_UNSUPPORTED || availability < pb.ObservationAvailability_OBSERVATION_AVAILABILITY_UNSPECIFIED || availability > pb.ObservationAvailability_OBSERVATION_AVAILABILITY_UNAVAILABLE {
		return unknown, nil
	}
	// Normalize the contradictory unsupported-but-available pair to unknown.
	if support == pb.ObservationSupport_OBSERVATION_SUPPORT_UNSUPPORTED && availability == pb.ObservationAvailability_OBSERVATION_AVAILABILITY_AVAILABLE {
		return unknown, nil
	}
	return &pb.ObservationReadiness{Support: support, Availability: availability}, nil
}
