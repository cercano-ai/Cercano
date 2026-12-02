package proto

// LifecycleResume may include an ErrorInfo with this domain and reason on a
// DeadlineExceeded returned while waiting on an observed exact-epoch terminal
// close. This is retry guidance only, not authorization or recovery evidence.
const (
	OwnershipStatusDomain      = "ownership.cercano.ai"
	TerminalClosePendingReason = "TERMINAL_CLOSE_PENDING"
)
