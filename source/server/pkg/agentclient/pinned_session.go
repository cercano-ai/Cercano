package agentclient

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"net"
	"time"

	"cercano/source/server/pkg/devhostauth"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/connectivity"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// PinnedSessionIntent names an existing retained session. It is never permission
// to acquire, attach, discover an executable, launch, or migrate to another host.
// Endpoint is selected by the caller, not discovered during retries.
type PinnedSessionIntent struct {
	auth                                    *devhostauth.Auth
	terminalID                              string
	Endpoint, HostInstance, Build, Contract string
	SchemaVersion                           int32
	ConversationID, OwnershipEpoch          string
}

var ErrPinnedSession = errors.New("pinned session validation failed; explicit resume required")

// SessionCheckError preserves the explicit lifecycle refusal for callers.
type SessionCheckError struct{ State proto.RetainedSessionState }

func (e *SessionCheckError) Error() string { return fmt.Sprintf("%v: %s", ErrPinnedSession, e.State) }
func (e *SessionCheckError) Unwrap() error { return ErrPinnedSession }

// These keys are binding metadata, not authority. Normal handlers must validate
// the exact owner and hold their own work/attachment tickets atomically.
const (
	PinnedHostMetadata         = "cercano-host-instance"
	PinnedConversationMetadata = "cercano-conversation-id"
	PinnedEpochMetadata        = "cercano-ownership-epoch"
	PinnedTerminalMetadata     = "cercano-terminal-attachment"

	// Response header on a paged history read without tool data.
	HistoryAccessMetadata = "cercano-history-access"
	HistoryMessagesOnly   = "messages"
)

// DialPinnedSession performs only TCP + read-only validation. No watcher launches
// or replaces hosts. Explicit reconnect (and ordinary internal retry) retains the
// same immutable intent and revalidates on a fresh single-use transport.
func DialPinnedSession(ctx context.Context, intent PinnedSessionIntent) (*Client, error) {
	if intent.Endpoint == "" || intent.HostInstance == "" || intent.Contract == "" || intent.SchemaVersion <= 0 || intent.ConversationID == "" || intent.OwnershipEpoch == "" {
		return nil, fmt.Errorf("%w: incomplete intent", ErrPinnedSession)
	}
	var token [16]byte
	if _, err := rand.Read(token[:]); err != nil {
		return nil, err
	}
	intent.terminalID = hex.EncodeToString(token[:])
	c, err := connectIntent(ctx, intent.Endpoint, 2*time.Second, &intent)
	if err != nil {
		return nil, err
	}
	c.addr, c.pinned, c.stopWatch = intent.Endpoint, &intent, make(chan struct{})
	c.pinnedWatchDone = make(chan struct{})
	go c.watchPinnedTransport()
	return c, nil
}

// watchPinnedTransport observes only; it never asks gRPC to reconnect an
// unvalidated transport. Each lost transport gets one bounded recovery through
// the same gate used by RPCs. Failed recovery waits for explicit user action.
func (c *Client) watchPinnedTransport() {
	defer close(c.pinnedWatchDone)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go func() {
		select {
		case <-c.stopWatch:
			cancel()
		case <-ctx.Done():
		}
	}()
	var observed *grpcConn
	for ctx.Err() == nil {
		conn := c.readConn()
		if conn == nil || conn == observed {
			select {
			case <-ctx.Done():
				return
			case <-time.After(50 * time.Millisecond):
			}
			continue
		}
		state := conn.GetState()
		if state == connectivity.Ready {
			conn.WaitForStateChange(ctx, state)
			continue
		}
		if ctx.Err() != nil {
			return
		}
		observed = conn
		_ = c.reconnectPinnedTransport(ctx, conn)
	}
}

// DialAuthenticatedPinnedSession loads a private per-host token once, before
// any RPC, and retains it across reconnects without discovery or process launch.
func DialAuthenticatedPinnedSession(ctx context.Context, intent PinnedSessionIntent, tokenFile string) (*Client, error) {
	host, _, err := net.SplitHostPort(intent.Endpoint)
	if err != nil || net.ParseIP(host) == nil || !net.ParseIP(host).IsLoopback() {
		return nil, fmt.Errorf("authenticated development endpoint must be literal loopback TCP")
	}
	auth, err := devhostauth.Load(intent.HostInstance, tokenFile)
	if err != nil {
		return nil, err
	}
	intent.auth = auth
	return DialPinnedSession(ctx, intent)
}

// ReconnectPinnedSession always revalidates, even if gRPC still reports Ready.
// Failure closes the old transport and cannot change the original intent.
func (c *Client) ReconnectPinnedSession(ctx context.Context) error {
	if c.pinned == nil {
		return fmt.Errorf("%w: not a pinned client", ErrPinnedSession)
	}
	return c.reconnectPinnedTransport(ctx, nil)
}

// A connection identity fences delayed failures from an already replaced stream.
// Explicit reconnect passes nil and always revalidates.
func (c *Client) reconnectPinnedTransport(ctx context.Context, failed *grpcConn) error {
	return c.recoverPinnedTransport(ctx, failed, false)
}

// Only a new user submission may retry a completed transient failure. Observers
// retain its cached result; callers already waiting share the same generation.
func (c *Client) recoverPinnedTransport(ctx context.Context, failed *grpcConn, demand bool) (result error) {
	select {
	case <-c.stopWatch:
		return errClientClosed
	default:
	}
	ctx, cancel := context.WithTimeout(ctx, 3*time.Second)
	defer cancel()
	go func() {
		select {
		case <-c.stopWatch:
			cancel()
		case <-ctx.Done():
		}
	}()
	c.connMu.Lock()
	if c.pinnedGate == nil {
		c.pinnedGate = make(chan struct{}, 1)
	}
	generation := c.pinnedRecoveryGeneration
	gate := c.pinnedGate
	c.connMu.Unlock()
	select {
	case gate <- struct{}{}:
	case <-ctx.Done():
		return ctx.Err()
	case <-c.stopWatch:
		return errClientClosed
	}
	defer func() { <-gate }()
	if err := ctx.Err(); err != nil {
		return err
	}
	select {
	case <-c.stopWatch:
		return errClientClosed
	default:
	}
	c.connMu.Lock()
	if failed != nil && c.conn != failed {
		c.connMu.Unlock()
		return nil
	}
	if failed != nil && (generation != c.pinnedRecoveryGeneration || (c.pinnedRecoveryErr != nil && (!demand || !transientPinnedFailure(c.pinnedRecoveryErr)))) {
		err := c.pinnedRecoveryErr
		c.connMu.Unlock()
		return err
	}
	c.connMu.Unlock()
	defer func() {
		c.connMu.Lock()
		c.pinnedRecoveryGeneration++
		c.pinnedRecoveryErr = result
		c.connMu.Unlock()
	}()
	c.setState(ConnStateReconnecting, 1, nil)
	if old := c.readConn(); old != nil {
		_ = old.Close()
	}
	fresh, err := connectIntent(ctx, c.pinned.Endpoint, 2*time.Second, c.pinned)
	if err != nil {
		c.setState(ConnStateFailed, 1, err)
		return err
	}
	c.connMu.Lock()
	select {
	case <-c.stopWatch:
		c.connMu.Unlock()
		_ = fresh.Close()
		return errClientClosed
	default:
	}
	if err := ctx.Err(); err != nil {
		c.connMu.Unlock()
		_ = fresh.Close()
		return err
	}
	c.conn, c.agent = fresh.conn, fresh.agent
	c.connMu.Unlock()
	c.setState(ConnStateConnected, 1, nil)
	return nil
}

func transientPinnedFailure(err error) bool {
	// Lifecycle, credential and policy refusals are never demand-retried.
	var refusal *SessionCheckError
	if errors.As(err, &refusal) || errors.Is(err, ErrCredentialIsolation) {
		return false
	}
	switch status.Code(err) {
	case codes.Unauthenticated, codes.PermissionDenied:
		return false
	case codes.Unavailable, codes.DeadlineExceeded:
		return true
	}
	return errors.Is(err, context.DeadlineExceeded)
}

// pinnedTransportLost reports whether an RPC on a pinned client lost its
// transport. Recovery, often started by the standing connection watcher,
// closes the failed connection before it redials. An RPC that is still on that
// connection then sees Canceled ("client connection is closing") rather than
// Unavailable. Both cases must go through recovery, so a changed host is
// refused instead of surfacing as a bare cancellation.
func pinnedTransportLost(err error, used *grpcConn) bool {
	if isUnavailable(err) {
		return true
	}
	return status.Code(err) == codes.Canceled && used != nil && used.GetState() == connectivity.Shutdown
}

// preparePinnedDemand runs before a Chat RPC is created, never as a replay.
func (c *Client) preparePinnedDemand(ctx context.Context) error {
	if c.pinned == nil {
		return nil
	}
	c.connMu.Lock()
	conn, previous := c.conn, c.pinnedRecoveryErr
	c.connMu.Unlock()
	if previous == nil && conn != nil && conn.GetState() == connectivity.Ready {
		return nil
	}
	return c.recoverPinnedTransport(ctx, conn, true)
}

// Never replay chat: even an error opening a server stream can follow delivery.
func (c *Client) recoverChatTransport(ctx context.Context, failed *grpcConn, cause error) error {
	if c.pinned == nil || !pinnedTransportLost(cause, failed) {
		return cause
	}
	if err := c.reconnectPinnedTransport(ctx, failed); err != nil {
		return fmt.Errorf("connection recovery failed; stream interrupted; remaining request outcome unknown; not resent (inspect conversation before sending again): %w (recovery: %w)", cause, err)
	}
	return fmt.Errorf("connection restored; stream interrupted; remaining request outcome unknown; not resent (inspect conversation before sending again): %w", cause)
}

func validatePinnedSession(ctx context.Context, agent proto.AgentClient, p PinnedSessionIntent) error {
	id, err := agent.GetDevelopmentHostIdentity(ctx, &proto.GetDevelopmentHostIdentityRequest{})
	if err != nil {
		return fmt.Errorf("%w: identity: %w", ErrPinnedSession, err)
	}
	if id.GetHostInstance() != p.HostInstance || id.GetContract() != p.Contract || id.GetSchemaVersion() != p.SchemaVersion {
		return fmt.Errorf("%w: host identity/contract/schema mismatch", ErrPinnedSession)
	}
	if id.GetRetired() {
		return &SessionCheckError{proto.RetainedSessionState_RETAINED_SESSION_STATE_RETIRED}
	}
	check, err := agent.CheckRetainedSession(ctx, &proto.CheckRetainedSessionRequest{HostInstance: p.HostInstance, ConversationId: p.ConversationID, OwnershipEpoch: p.OwnershipEpoch})
	if err != nil {
		return fmt.Errorf("%w: session: %w", ErrPinnedSession, err)
	}
	if check.GetState() != proto.RetainedSessionState_RETAINED_SESSION_STATE_RETAINED {
		return &SessionCheckError{check.GetState()}
	}
	return nil
}

func pinnedMetadataOptions(p PinnedSessionIntent) []grpc.DialOption {
	bind := func(ctx context.Context) context.Context {
		md, _ := metadata.FromOutgoingContext(ctx)
		md = md.Copy()
		md.Set(PinnedHostMetadata, p.HostInstance)
		md.Set(PinnedConversationMetadata, p.ConversationID)
		md.Set(PinnedEpochMetadata, p.OwnershipEpoch)
		md.Set(PinnedTerminalMetadata, p.terminalID)
		return metadata.NewOutgoingContext(ctx, md)
	}
	return []grpc.DialOption{
		grpc.WithUnaryInterceptor(func(ctx context.Context, method string, req, reply any, cc *grpc.ClientConn, invoke grpc.UnaryInvoker, opts ...grpc.CallOption) error {
			return invoke(bind(ctx), method, req, reply, cc, opts...)
		}),
		grpc.WithStreamInterceptor(func(ctx context.Context, desc *grpc.StreamDesc, cc *grpc.ClientConn, method string, stream grpc.Streamer, opts ...grpc.CallOption) (grpc.ClientStream, error) {
			return stream(bind(ctx), desc, cc, method, opts...)
		}),
	}
}

// ConnectionFailureMessage classifies display text without replacing the original
// error. Callers retain status codes and errors.Is identity for diagnostics.
func ConnectionFailureMessage(err error) string {
	switch status.Code(err) {
	case codes.Unauthenticated:
		return "Authentication failed. Check credentials before reconnecting."
	case codes.PermissionDenied:
		return "Access refused. Check authorization before reconnecting."
	}
	if errors.Is(err, ErrPinnedSession) {
		return "Session binding is no longer valid. Explicitly reopen/resume the conversation."
	}
	if errors.Is(err, ErrCredentialIsolation) {
		return "Connection refused by credential isolation policy. Check host configuration before reconnecting."
	}
	// Refusal markers outrank an accompanying transport timeout/unavailability,
	// matching the demand-retry policy without changing the diagnostic error.
	if status.Code(err) == codes.Unavailable || status.Code(err) == codes.DeadlineExceeded || errors.Is(err, context.DeadlineExceeded) {
		return "Agent unreachable. Send again when the host is available; inspect the conversation first if an earlier request was interrupted."
	}
	return "Connection recovery stopped. Check connection diagnostics before reconnecting."
}

// Pinned reports whether this client is bound to one chat on a host that verifies
// terminal ownership.
func (c *Client) Pinned() bool { return c.pinned != nil }
