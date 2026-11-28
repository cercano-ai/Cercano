package conversation

// CompactionWriteRefused proves SaveCompaction returned before entering its
// mutation path. It must not wrap errors from SQL execution or commit.
// Consumers should require this exact error, not search joined error trees:
// another error in such a tree may describe an unresolved mutation.
type CompactionWriteRefused struct{ Err error }

func (e *CompactionWriteRefused) Error() string { return e.Err.Error() }
func (e *CompactionWriteRefused) Unwrap() error { return e.Err }
