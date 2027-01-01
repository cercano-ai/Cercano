package main

import (
	"cercano/source/computeruse/backend/cua"
	"cercano/source/computeruse/backend/cua/mcpstdio"
	"context"
	"os"
	"time"
)

// Fixed fixture ABI: 3 reads peer, 4 writes peer, 5 retains ownership witness.
// No process factory, executable selection, target selection or live endpoint.
func syntheticPipes() bool {
	r, w := os.NewFile(3, "synthetic-read"), os.NewFile(4, "synthetic-write")
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	x, err := mcpstdio.NewPipes(ctx, mcpstdio.Limits{
		FrameBytes: capBytes, SessionBytes: 2 * capBytes, ResponseBytes: capBytes,
		InitTimeout: time.Second, CallTimeout: time.Second, CloseTimeout: 200 * time.Millisecond,
	}, r, w)
	if err != nil {
		return false
	}
	out, err := cua.ExecuteWindowObservation(ctx, x, cua.WindowObservationRequest{
		Target: cua.WindowTarget{ProcessID: 123, WindowID: 456}, SessionLabel: "observation-trial",
		Limits:            cua.ObservationLimits{ImageMaxDimension: 512, AXMaxNodes: 64, AXMaxDepth: 8, AXTimeoutMS: 2000},
		IncludeScreenshot: true, IncludeAccessibilityTree: true,
	}, cua.ResultLimits{JSONBytes: capBytes, ContentBlocks: 8, ImageBytes: 2 << 20, PixelWidth: 512, PixelHeight: 512, PixelArea: 512 * 512})
	valid := validateObservation(out, err)
	closed := x.Close() == nil
	if valid && closed {
		_, err = os.Stdout.Write([]byte("synthetic_validated\n"))
		return err == nil
	}
	return false
}
