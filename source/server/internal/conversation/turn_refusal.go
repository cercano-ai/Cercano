package conversation

// TurnWriteRefused proves Append observed cancellation before entering its
// transaction. It is deliberately distinct from SQL/commit errors (including
// cancellation returned by SQL). Consumers must use a direct type assertion:
// an outer error can contain independent failures, not just this proof.
type TurnWriteRefused struct{ Err error }

func (e *TurnWriteRefused) Error() string { return e.Err.Error() }
func (e *TurnWriteRefused) Unwrap() error { return e.Err }
