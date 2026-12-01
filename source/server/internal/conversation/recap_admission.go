package conversation

import "context"

type recapAdmissionRefusal struct{}

func (recapAdmissionRefusal) Error() string { return context.Canceled.Error() }
func (recapAdmissionRefusal) Unwrap() error { return context.Canceled }

// NewRecapAdmissionRefusal is for the recap scheduler only, at a boundary
// where it can prove it accepted no work for this scheduling attempt.
func NewRecapAdmissionRefusal() error { return recapAdmissionRefusal{} }

// IsRecapAdmissionRefusal requires direct proof; generic cancellation, wrapped
// or joined failures, and accepted work outcomes are not evidence of refusal.
func IsRecapAdmissionRefusal(err error) bool {
	_, ok := err.(recapAdmissionRefusal)
	return ok
}
