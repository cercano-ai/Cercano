package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"image"
	"image/png"
	"testing"
)

func TestSyntheticOnly(t *testing.T) {
	var b bytes.Buffer
	if png.Encode(&b, image.NewNRGBA(image.Rect(0, 0, 2, 3))) != nil {
		t.Fatal("fixture")
	}
	meta := map[string]any{"pid": 123, "window_id": 456, "screenshot_width": 2, "screenshot_height": 3, "screenshot_scale": 1, "screenshot_frame_valid": true, "capture_id": "synthetic", "snapshot_id": "synthetic", "tree_markdown": marker, "elements_complete": true}
	root := map[string]any{"content": []any{map[string]any{"type": "image", "mimeType": "image/png", "data": base64.StdEncoding.EncodeToString(b.Bytes())}}, "structuredContent": meta}
	wire := func() []byte { data, _ := json.Marshal(root); return data }
	if !decode(wire(), 123, 456) {
		t.Fatal("positive fixture rejected")
	}
	if decode(wire(), 123, 457) {
		t.Fatal("wrong target accepted")
	}
	meta["tree_markdown"] = "other synthetic text"
	if decode(wire(), 123, 456) {
		t.Fatal("missing marker accepted")
	}
	meta["tree_markdown"] = marker
	meta["elements_complete"] = false
	if !decode(wire(), 123, 456) {
		t.Fatal("partial with both modalities rejected")
	}
	delete(meta, "tree_markdown")
	if decode(wire(), 123, 456) {
		t.Fatal("missing tree accepted")
	}
	meta["tree_markdown"] = marker
	images := root["content"]
	root["content"] = []any{}
	if decode(wire(), 123, 456) {
		t.Fatal("missing screenshot accepted")
	}
	root["content"] = images
	if decode(wire(), 124, 456) {
		t.Fatal("wrong process accepted")
	}
	// Preserve a valid PNG header while corrupting its compressed image data.
	bad := append([]byte(nil), b.Bytes()...)
	bad[len(bad)/2] ^= 0xff
	root["content"] = []any{map[string]any{"type": "image", "mimeType": "image/png", "data": base64.StdEncoding.EncodeToString(bad)}}
	if decode(wire(), 123, 456) {
		t.Fatal("corrupt PNG accepted")
	}
	if decode([]byte(`{"result":{}}`), 123, 456) {
		t.Fatal("RPC wrapper accepted")
	}
	if decode(bytes.Repeat([]byte("x"), capBytes+1), 123, 456) {
		t.Fatal("oversize accepted")
	}
}
