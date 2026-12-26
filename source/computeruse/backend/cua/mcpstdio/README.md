# Private bounded MCP stdio exchange

This adapter implements CUA's `CallTool` exchange shape using the official MCP Go SDK v1.3.1. It is not a general MCP client or a driver discovery mechanism. Only `get_window_state` is allowed. It serializes the complete SDK `CallToolResult` (including all content blocks, structured content and `isError`), not the JSON-RPC envelope. An MCP `isError` result is preserved rather than converted into a transport error.

## Explicit construction and ownership

`NewProcess(ctx, LaunchConfig{Executable: absoluteExecutable, Socket: absoluteSocket, Environment: explicitEnvironment}, limits)` is supported on Darwin only. It runs exactly `absoluteExecutable mcp --embedded --socket absoluteSocket`, with no shell, discovery, daemon start, `--direct`, retry or reconnect. Stderr goes to the null device. Other production platforms, including Windows, return the static configuration error.

Both paths must be absolute and contain no NUL. `Environment` is the complete child environment, not additions to the parent: it must be non-nil and contain each exact assignment `CUA_DRIVER_RS_TELEMETRY_ENABLED=false`, `DO_NOT_TRACK=1`, and `CUA_DRIVER_RS_UPDATE_CHECK=false` exactly once. Missing, alternative (even equivalent boolean spellings), or conflicting values return static `ErrConfig` before factory creation or spawn. The exported immutable string constants `TelemetryDisabledEnv`, `DoNotTrackEnv`, and `UpdateCheckDisabledEnv` provide these assignments; there is no mutable global default slice. Prior empty-environment support is superseded for Cua `NewProcess`: `[]string{}` is rejected, even though generic internal syntax/snapshot validation can accept it. No variables are inherited, selected, inserted or overwritten by this package; other explicit entries are preserved. Each entry must have a nonempty key followed by `=`; values may be empty or contain further `=` characters. NUL anywhere and duplicate exact keys are rejected with the static `ErrConfig`. Key comparisons are case-sensitive. Configuration and limits are validated before factory creation or spawn, and the environment is copied before factory use. Callers must not mutate it concurrently with the call; mutation after the snapshot cannot change the launch.

This enforces existing approved Cua launch opt-out intent, not a new desktop/security authority policy or an inherited-environment allowlist. Narrow pinned upstream [source evidence and limitations](testdata/README.md) explain the controls; synthetic-child tests do not prove driver runtime behavior.

All limits must be positive; the session budget must be at least one frame. Initialization, each call (including waiting for another call), and close have explicit timeouts. Calls are serialized. A transport failure, budget violation or cancellation closes both pipes and terminates the owned process group. Close is idempotent and bounded; a delayed OS reaper can outlive Close's timeout. There is exactly one Wait owner. Darwin observes leader exit with kqueue before reaping, terminates the owned group while the leader PID remains reserved, then reaps; it does not signal a potentially reused PID after Wait. Leader Wait confirms only leader reaping, not descendant reaping. Descendants that deliberately escape the owned process group are outside this containment contract. Termination, exit-observation, or reaping failures are returned as the static `ErrExchange` (including on repeated Close); a nonzero leader exit status alone is not a reaping failure, and an already absent group (`ESRCH`) is not a kill failure.

`New` accepts a **trusted** factory for testing/integration. The factory must promptly honor its initialization context, return exclusively owned interruptible pipes, discard stderr, and supply prompt/nonblocking Close and Terminate operations. It must not return a partial child on error or share a process. `Terminate` returns an error when group termination fails; `Wait` returns an error for reaping/observation failures (not merely a nonzero child exit status). The adapter cannot enforce these contracts against arbitrary Go callbacks. The outgoing SDK connection is published before starting the sole Wait owner and explicitly closed on every session cleanup, including failed initialization and immediate child exit. SDK Close signals its unread EOF delivery without waiting for reader completion; no extra cleanup goroutine or Wait owner is introduced.

## Framing and privacy

`LaunchConfig` implements value-receiver `fmt.Formatter`: diagnostic formatting
of a value or pointer (including `%v`, `%+v`, and `%#v`) emits only
`mcpstdio.LaunchConfig[REDACTED]`, without executable, socket, or environment
contents for verbs dispatched to `Format`. Go's `%T` and `%p` bypass the
formatter: `%T` reports the type and `%p` on a pointer reports an address, but
invalid `%p` on a non-pointer value can disclose fields in fmt's error output.
Do not use that form. This is a narrow diagnostic-formatting guard, not secret
storage: direct field access and serialization (for example, JSON) remain
sensitive and must not be logged or disclosed.

The byte gate accepts only complete newline-terminated physical lines, bounded including the newline. It validates the complete line before exposing any message. Every stdout byte spends the session budget, including initialization, unsolicited notifications and blank/whitespace lines. Read-ahead is also capped at the session budget. A complete line gets an SDK IOTransport decoder over that bounded buffer; the SDK performs all JSON-RPC/MCP parsing. A second SDK read must return EOF, rejecting multiple values on one line. Multiline JSON and unterminated final lines fail closed.

During calls the physical-line limit is conservatively tightened to the minimum of FrameBytes, ResponseBytes and the caller's maxResponseBytes. Thus the caller's limit includes the incoming RPC envelope/newline and can reject a result whose serialization alone would fit. The final serialized result is independently checked against both response limits. SDK allocations are bounded by admitted frame bytes (not an exact Go heap quota); serialization may temporarily allocate more than the final-response limit before rejection. No payloads or raw errors are logged/returned; SDK logging is discarded and outward errors are static. Returned successful buffers are caller-owned. This provides no claim about daemon-side payload retention or expiry, or cryptographic erasure of SDK/Go memory.

## Offline verification

Dependencies use the server's SDK v1.3.1, jsonschema-go v0.4.2 and segmentio/encoding v0.5.4 conventions. The component keeps its existing x/sys v0.37.0 selection. No vendored/substitute protocol implementation is used.

`TestLaunchConfigFormatRedacted` uses only synthetic executable/socket paths and
`MCPSTDIO_REVIEW_SECRET=SYNTHETIC_ONLY_SENTINEL`, for values and pointers across
all verbs dispatched to `Format`, flags, width, and precision. Before adding the
formatter, its offline `go test -mod=readonly -run=^TestLaunchConfigFormatRedacted$
-count=1 ./backend/cua/mcpstdio` run failed: `%v`, `%+v`, and `%#v` disclosed both
paths and the environment sentinel for values and pointers. The formatter emits
one static redacted string instead. No real environment is read by this test.

Focused race and vet tests use only SDK-backed test children or in-memory pipes. The Darwin process test launches this package's test executable, verifies stderr is the null device, observes owned descendant exit, and checks that a separately owned child survives. It never launches a driver, help/status command, or native endpoint. Tests cover result fidelity, allowlisting, response bounds, invalid/oversized/unterminated/multiline frames, aggregate unsolicited/whitespace budgets, blocked initialization/calls, cancellation, EOF and bounded idempotent cleanup. Windows is compile-tested only, not runtime-supported.

Run with `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local GOWORK=off` and the repository's ignored offline fixture `GOMODCACHE`:

```
go test -mod=readonly -race -count=3 -timeout=30s ./backend/cua/mcpstdio
go vet -mod=readonly ./backend/cua/mcpstdio
```

## Externally supervised inherited pipes

`NewPipes(ctx, limits, reader, writer)` reuses the same SDK initialization,
framing/session/response budgets, one-tool restriction and static errors as
`New`. It takes stream ownership after argument validation, including on failed
initialization. Invalid arguments leave streams with the caller. Streams must
support prompt, concurrent-safe Close that interrupts reads/writes.

Its idempotent `Close` closes only stream/SDK connection resources and reports
stream close failures; it never signals or reaps a process. Close success is NOT
process cleanup confirmation. No dummy Child callbacks are installed. `New` and
`NewProcess` retain their existing group-termination and sole-reaper guarantees.
A parent supervisor must launch and retain the transport independently of the
worker, including during failed initialization, worker stall, crash or SIGKILL.
The worker must not be assigned process ownership through this API.
