package server

import (
	"context"
	"errors"
	"net"

	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/peer"
)

// Never forward dependency error strings: browser, storage and HTTP errors may
// contain sensitive request data. All wire copy is selected here.
func googleFailure(err error, connecting bool) *proto.GoogleAccountStatus {
	r := &proto.GoogleAccountStatus{Done: true, State: "upstream-unavailable", Action: "Google authorization unavailable; try again", UpstreamState: "disabled"}
	switch {
	case errors.Is(err, googleworkspace.ErrStopped):
		r.State = "stopped"
		r.Action = "Restart the agent"
	case errors.Is(err, googleworkspace.ErrSetupRequired):
		r.State = "setup-required"
		r.Action = "Configure approved Google desktop registration and scopes, then restart"
	case errors.Is(err, googleworkspace.ErrScopes):
		r.State = "insufficient-grant"
		r.Action = "Reconnect and grant all approved permissions"
	case errors.Is(err, googleworkspace.ErrCredential):
		r.State = "storage-unavailable"
		r.Action = "Repair Google credential storage and reconnect"
	case connecting && err.Error() == "Google Workspace consent denied":
		r.State = "permission-declined"
		r.Action = "Google permission was declined; reconnect when ready"
	case errors.Is(err, googleworkspace.ErrLoginRequired), errors.Is(err, googleworkspace.ErrIdentity), errors.Is(err, googleworkspace.ErrIdentityMismatch):
		r.State = "reauthentication-required"
		r.Action = "Reconnect Google"
	case errors.Is(err, context.Canceled), errors.Is(err, context.DeadlineExceeded):
		r.State = "cancelled"
		r.Action = "Sign-in cancelled or timed out"
	}
	return r
}
func (s *Server) googleStatus(ctx context.Context) *proto.GoogleAccountStatus {
	if s.googleLifecycle == nil {
		return googleFailure(googleworkspace.ErrSetupRequired, false)
	}
	st, err := s.googleLifecycle.Status(ctx)
	if err != nil {
		r := googleFailure(err, false)
		if st.State == "credential-unavailable" && r.State == "upstream-unavailable" {
			r.State = "storage-unavailable"
			r.Action = "Repair Google credential storage and reconnect"
		}
		return r
	}
	return &proto.GoogleAccountStatus{State: st.State, Action: st.Action, Subject: st.Account.Subject, Email: st.Account.Email, CredentialConnected: st.Account.Connected, UpstreamState: s.googleLifecycle.PrivateToolsState(), Done: true}
}
func (s *Server) GetGoogleStatus(ctx context.Context, _ *proto.GoogleAccountRequest) (*proto.GoogleAccountStatus, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	return s.googleStatus(ctx), nil
}
func localGooglePeer(ctx context.Context) bool {
	p, ok := peer.FromContext(ctx)
	if !ok || p.Addr == nil {
		return false
	}
	a, ok := p.Addr.(*net.TCPAddr)
	return ok && a.IP.IsLoopback()
}
func (s *Server) ConnectGoogle(_ *proto.GoogleAccountRequest, stream proto.Agent_ConnectGoogleServer) error {
	ctx, work, err := s.beginOrdinaryServiceWork(stream.Context(), "")
	if err != nil {
		return err
	}
	defer work.finish()
	// Peer evidence, never a caller's topology assertion. Forwarding a loopback
	// connection cannot be distinguished from a desktop client; see report.
	if !localGooglePeer(ctx) {
		return stream.Send(&proto.GoogleAccountStatus{State: "unsupported-topology", Action: "Google sign-in requires the agent and browser on the same desktop; remote/container sign-in is unsupported", Done: true, UpstreamState: "disabled"})
	}
	if s.googleLifecycle == nil {
		return stream.Send(s.googleStatus(ctx))
	}
	if err := stream.Send(&proto.GoogleAccountStatus{State: "authorizing", Action: "Complete Google consent in this desktop's browser; tool actions still require separate permission", UpstreamState: "disabled"}); err != nil {
		return err
	}
	if err := s.googleLifecycle.Connect(ctx); err != nil {
		return stream.Send(googleFailure(err, true))
	}
	return stream.Send(s.googleStatus(ctx))
}
func (s *Server) DisconnectGoogle(ctx context.Context, _ *proto.GoogleAccountRequest) (*proto.GoogleAccountStatus, error) {
	ctx, work, err := s.beginOrdinaryServiceWork(ctx, "")
	if err != nil {
		return nil, err
	}
	defer work.finish()
	if s.googleLifecycle == nil {
		return s.googleStatus(ctx), nil
	}
	err = s.googleLifecycle.Disconnect(ctx)
	if errors.Is(err, googleworkspace.ErrRevocation) {
		return &proto.GoogleAccountStatus{State: "disconnected", Action: "Local credentials removed; remote revocation unconfirmed. Revoke access in Google account settings; issued tokens may remain valid", LocalRemoved: true, RevocationUnconfirmed: true, Done: true, UpstreamState: "disabled"}, nil
	}
	if err != nil {
		r := googleFailure(err, false)
		if r.State == "upstream-unavailable" {
			r.State = "storage-unavailable"
			r.Action = "Local removal could not be confirmed; repair Google credential storage"
		}
		return r, nil
	}
	r := s.googleStatus(ctx)
	r.LocalRemoved = true
	return r, nil
}
