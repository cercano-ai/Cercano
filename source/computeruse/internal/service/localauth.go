package service

import (
	"context"
	"errors"

	"cercano/source/computeruse/internal/broker"
	"cercano/source/computeruse/localauth"
	"google.golang.org/grpc/peer"
)

// CurrentBindingLookup is trusted authorization authority, not an enrollment or
// attachment creation hook. It must be bounded, honor ctx, and be concurrency
// safe. For this exact authenticated key AND transport binding it must return
// only an already-admitted compatible attachment with current enrollment,
// grants and an explicitly selected, validated desktop. No key-only cache or
// per-RPC attachment allocation is permitted. A fresh transport must not revive
// an old binding. The key bytes are an owned copy, not enrollment provenance.
//
// Composition must fence revocation, explicit detach, session/readiness and
// other authority changes against dispatch and retained access, covering ALL
// attachments affected by shared authority through Core.ChangeBatch. ChangeBatch
// invalidates work but does not deactivate attachments: readiness recovery still
// requires fresh validation, not automatic revival of old authority or leases.
// Transport loss invalidates its mapping, not the retained operation records;
// it is not explicit detach, cancellation or proof that work stopped. Preserve
// bounded reconciliation and approved retention. Rechecking here is not the
// dispatch fence. This bridge implements no stores, native checks or selection.
type CurrentBindingLookup func(context.Context, []byte, localauth.TransportBinding) (*broker.Attachment, error)

var ErrResolution = errors.New("service: identity resolution failed")

// NewLocalAuthResolver accepts only actual server-side localauth handshake
// evidence from gRPC peer context. AuthType strings, metadata, authority and
// certificate labels are never authentication inputs. Trusted in-process
// composition is responsible for preserving gRPC's authentic peer context.
// Lookup is mandatory and is called afresh on every resolution; nothing is
// cached or attached here. Callback failures are reduced to static errors.
func NewLocalAuthResolver(lookup CurrentBindingLookup) (AttachmentResolver, error) {
	if lookup == nil {
		return nil, ErrConfig
	}
	return func(ctx context.Context) (*broker.Attachment, error) {
		if ctx == nil {
			return nil, ErrUnauthenticated
		}
		p, ok := peer.FromContext(ctx)
		if !ok || p == nil {
			return nil, ErrUnauthenticated
		}
		id, ok := p.AuthInfo.(localauth.TransportIdentity)
		if !ok {
			return nil, ErrUnauthenticated
		}
		binding, ok := id.ServerBinding()
		if !ok {
			return nil, ErrUnauthenticated
		}
		a, err := lookup(ctx, id.PeerSPKI(), binding)
		switch {
		case errors.Is(err, ErrUnauthenticated):
			return nil, ErrUnauthenticated
		case errors.Is(err, ErrDenied), errors.Is(err, broker.ErrDenied):
			return nil, ErrDenied
		case errors.Is(err, broker.ErrIncompatible):
			return nil, broker.ErrIncompatible
		case err != nil:
			return nil, ErrResolution
		case a == nil:
			return nil, ErrUnauthenticated
		default:
			return a, nil
		}
	}, nil
}
