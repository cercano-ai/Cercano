package conversation

import "context"

// BackgroundSaveContext is for one save by an accounted background producer.
// Producers inherit the scheduling turn's cancellation, which can otherwise
// interrupt a save midway: the outcome is then unknown, or a required write is
// left with nobody to retry it, and either blocks release forever. The returned
// context keeps ctx's ownership capability but not its cancellation, and is
// bounded. If the save may be skipped, callers must pass an already canceled ctx
// to the store unchanged. The result is still accounted exactly as reported.
func BackgroundSaveContext(ctx context.Context) (context.Context, context.CancelFunc) {
	return context.WithTimeout(context.WithoutCancel(ctx), requiredWriteTimeout)
}
