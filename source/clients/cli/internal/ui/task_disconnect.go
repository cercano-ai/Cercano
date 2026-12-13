package ui

import (
	"fmt"
	"regexp"
	"strconv"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// taskDisconnectPrefix heads every task-update disconnect notice. It names the
// live-updates stream rather than the tasks themselves, so the notice cannot
// read as a task failure.
const taskDisconnectPrefix = "task progress feed lost: "

// grpcOversizeRe extracts the two byte counts gRPC embeds in oversize
// ResourceExhausted descriptions ("grpc: received message larger than max
// (N vs. M)"). The raw gRPC prose stays out of the transcript; only the
// useful sizes are carried over.
var grpcOversizeRe = regexp.MustCompile(`message larger than max \((\d+) vs\.?\s*(\d+)\)`)

// describeTaskDisconnect turns a subscription stream error into the concise,
// actionable body shown in the red error callout. gRPC oversize disconnects
// surface their cause (an update over the client's stream message limit) with
// the exact sizes preserved; every other cause keeps the raw error text.
func describeTaskDisconnect(err error) string {
	// status.FromError (not errors.As on *status.Status: *status.Status does
	// not implement error) unwraps wrapped gRPC status errors too.
	if st, ok := status.FromError(err); ok && st.Code() == codes.ResourceExhausted {
		if m := grpcOversizeRe.FindStringSubmatch(st.Message()); m != nil {
			sent, sentErr := strconv.ParseUint(m[1], 10, 64)
			limit, limitErr := strconv.ParseUint(m[2], 10, 64)
			if sentErr == nil && limitErr == nil {
				return taskDisconnectPrefix +
					fmt.Sprintf("a live update of %d bytes (%.1f MiB) exceeded the client's %d-byte (%.1f MiB) stream limit. Running tasks are unaffected; reconnect to resume live updates.",
						sent, float64(sent)/(1<<20), limit, float64(limit)/(1<<20))
			}
		}
	}
	return taskDisconnectPrefix + err.Error()
}
