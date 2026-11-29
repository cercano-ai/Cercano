package persistence

import (
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"context"
	"errors"
	"path/filepath"
	"testing"
)

type refusedAppendFailureStore struct {
	conversation.Store
	err error
}

func (s refusedAppendFailureStore) Append(context.Context, conversation.Turn) error { return s.err }

func TestRefusedTurnDoesNotHideIndependentOrUnknownFailure(t *testing.T) {
	store, err := conversation.Open(filepath.Join(t.TempDir(), "turns.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	for _, e := range []error{context.Canceled, &conversation.MutationError{Err: context.Canceled}, errors.Join(&conversation.TurnWriteRefused{Err: context.Canceled}, errors.New("independent"))} {
		ctx := WithWriteFailure(context.Background(), nil)
		s := &svc{convAgent: viewportResumeFakeAgent{store: refusedAppendFailureStore{Store: store, err: e}}}
		s.PersistTurn(ctx, "parent", llm.Message{Role: llm.RoleUser})
		if WriteFailure(ctx) == nil {
			t.Fatalf("lost uncertain failure: %T", e)
		}
	}
	ctx, cancel := context.WithCancel(WithWriteFailure(context.Background(), nil))
	cancel()
	independent := errors.New("independent")
	ReportWriteFailure(ctx, independent)
	s := &svc{convAgent: viewportResumeFakeAgent{store: store}}
	s.PersistTurn(ctx, "parent", llm.Message{Role: llm.RoleUser})
	if WriteFailure(ctx) != independent {
		t.Fatal("cleared independent failure")
	}
	assistant, cancel := context.WithCancel(WithWriteFailure(context.Background(), nil))
	cancel()
	s.PersistTurn(assistant, "parent", llm.Message{Role: llm.RoleAssistant})
	if WriteFailure(assistant) == nil {
		t.Fatal("assistant output silently lost")
	}
}
