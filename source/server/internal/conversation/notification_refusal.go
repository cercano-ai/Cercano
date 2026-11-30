package conversation

// NotificationWriteRefused proves HandleTaskNotification observed cancellation
// before entering storage. It says nothing about earlier writes or ownership
// validity, and leaves pending/claimed flags untouched. Consumers must use an
// exact type assertion, not errors.As: joined independent errors remain unsafe.
type NotificationWriteRefused struct{ Err error }

func (e *NotificationWriteRefused) Error() string { return e.Err.Error() }
func (e *NotificationWriteRefused) Unwrap() error { return e.Err }
