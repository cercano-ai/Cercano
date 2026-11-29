package main

import (
	"bytes"
	"encoding/json"
	"image/png"
	"io"
	"os"
	"strconv"
	"strings"

	"cercano/source/computeruse/backend/cua"
)

const capBytes = 8 << 20
const marker = "CERCANO_SYNTHETIC_OBSERVATION_7F42"

func decode(data []byte, pid, wid int64) bool {
	r := cua.WindowObservationRequest{
		Target: cua.WindowTarget{ProcessID: pid, WindowID: wid}, SessionLabel: "observation-trial",
		Limits:            cua.ObservationLimits{ImageMaxDimension: 512, AXMaxNodes: 64, AXMaxDepth: 8, AXTimeoutMS: 2000},
		IncludeScreenshot: true, IncludeAccessibilityTree: true,
	}
	out, err := cua.DecodeWindowState(data, r, cua.ResultLimits{
		JSONBytes: capBytes, ContentBlocks: 8, ImageBytes: 2 << 20,
		PixelWidth: 512, PixelHeight: 512, PixelArea: 512 * 512,
	})
	return validateObservation(out, err)
}

func validateObservation(out cua.WindowResult, err error) bool {
	if out.Observation != nil {
		defer clear(out.Observation.PNG)
	}
	if err != nil || (out.Kind != cua.ResultObservation && out.Kind != cua.ResultPartial) || out.Observation == nil {
		return false
	}
	o := out.Observation
	if !o.ScreenshotAvailable || !o.TreeAvailable || !strings.Contains(o.TreeMarkdown, marker) {
		return false
	}
	// The component validates PNG headers only. This trial also decompresses in memory.
	// Pixel allocation is bounded by the component's 512x512/area checks above.
	_, err = png.Decode(bytes.NewReader(o.PNG))
	return err == nil
}

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--synthetic-pipes" {
		if !syntheticPipes() {
			os.Exit(1)
		}
		return
	}
	// Never print decoder errors, text, identifiers or payloads.
	ok := false
	if len(os.Args) == 3 {
		pid, e1 := strconv.ParseInt(os.Args[1], 10, 64)
		wid, e2 := strconv.ParseInt(os.Args[2], 10, 64)
		data, err := io.ReadAll(io.LimitReader(os.Stdin, capBytes+1))
		if e1 == nil && e2 == nil && err == nil && len(data) <= capBytes {
			ok = decode(data, pid, wid)
		}
		clear(data)
	}
	json.NewEncoder(os.Stdout).Encode(map[string]bool{"decoded_synthetic_window": ok})
	if !ok {
		os.Exit(1)
	}
}
