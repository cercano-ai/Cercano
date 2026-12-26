package cua

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"image/png"
	"io"
	"math"
	"strings"
	"unicode/utf8"
)

// ResultLimits are mandatory local resource bounds, independent of driver limits.
// JSONBytes also bounds all temporary text/metadata storage. No defaults apply.
type ResultLimits struct {
	JSONBytes, ContentBlocks, ImageBytes int
	PixelWidth, PixelHeight, PixelArea   int64
}

var (
	ErrResultLimits = errors.New("cua: positive result limits required")
	ErrResultShape  = errors.New("cua: invalid tool result")
	ErrResultBound  = errors.New("cua: result exceeds local limits")
	ErrResultTarget = errors.New("cua: observation target mismatch")
	ErrResultImage  = errors.New("cua: invalid PNG content")
)

// ResultKind describes structure, not effect, freshness, or authorization.
type ResultKind uint8

const (
	ResultPartial ResultKind = iota
	ResultObservation
	ResultRefused
)

// WindowResult contains sensitive data. Refused results have no Observation.
// Text is preserved verbatim, never interpreted as metadata or diagnostics.
type WindowResult struct {
	Kind        ResultKind
	Text        []string
	Observation *WindowObservation
}

func (WindowResult) Format(s fmt.State, _ rune) { io.WriteString(s, "cua.WindowResult[REDACTED]") }

// WindowObservation is macOS-only structural metadata, not capture.Metadata.
// PNG is header-validated ONLY; image payload integrity is not established.
// ScreenshotAvailable requires image, matching dimensions, positive scale,
// frame_valid:true and a nonempty capture ID. It is NOT action authorization.
// Optional bool pointers preserve unknown versus false.
type WindowObservation struct {
	Target                                WindowTarget
	PNG                                   []byte
	Width, Height                         int64
	ScreenshotScale                       *float64
	ScreenshotFrameValid                  *bool
	CaptureID, SnapshotID, TreeMarkdown   string
	Degraded, Truncated, ElementsComplete *bool
	ScreenshotAvailable, TreeAvailable    bool
}

func (WindowObservation) Format(s fmt.State, _ rune) {
	io.WriteString(s, "cua.WindowObservation[REDACTED]")
}

// DecodeWindowState accepts one complete MCP CallToolResult, not a JSON-RPC
// response or CLI wrapper. It performs no I/O. Request validation comes first.
func DecodeWindowState(data []byte, request WindowObservationRequest, limits ResultLimits) (WindowResult, error) {
	if err := request.Validate(); err != nil {
		return WindowResult{}, err
	}
	if limits.Validate() != nil {
		return WindowResult{}, ErrResultLimits
	}
	if len(data) > limits.JSONBytes {
		return WindowResult{}, ErrResultBound
	}
	if !utf8.Valid(data) {
		return WindowResult{}, ErrResultShape
	}
	d := json.NewDecoder(bytes.NewReader(data))
	d.UseNumber()
	v, err := readResultValue(d, 0, limits.ContentBlocks, false)
	if err != nil {
		return WindowResult{}, err
	}
	if _, err := d.Token(); err != io.EOF {
		return WindowResult{}, ErrResultShape
	}
	root, ok := v.(map[string]any)
	if !ok {
		return WindowResult{}, ErrResultShape
	}
	for k := range root {
		if k != "content" && k != "isError" && k != "structuredContent" {
			return WindowResult{}, ErrResultShape
		}
	}
	blocks, ok := root["content"].([]any)
	if !ok {
		return WindowResult{}, ErrResultShape
	}
	refused := false
	if v, exists := root["isError"]; exists {
		refused, ok = v.(bool)
		if !ok {
			return WindowResult{}, ErrResultShape
		}
	}
	var result WindowResult
	var image []byte
	keepImage := false
	defer func() {
		if !keepImage {
			clear(image)
		}
	}()
	for _, b := range blocks {
		block, ok := b.(map[string]any)
		if !ok {
			return WindowResult{}, ErrResultShape
		}
		switch block["type"] {
		case "text":
			text, ok := block["text"].(string)
			if !ok {
				return WindowResult{}, ErrResultShape
			}
			result.Text = append(result.Text, text)
		case "image":
			if image != nil || !request.IncludeScreenshot || block["mimeType"] != "image/png" {
				return WindowResult{}, ErrResultImage
			}
			encoded, ok := block["data"].(string)
			if !ok {
				return WindowResult{}, ErrResultImage
			}
			image, err = decodePNG(encoded, request, limits)
			if err != nil {
				return WindowResult{}, err
			}
		default:
			return WindowResult{}, ErrResultShape
		}
	}
	// Refusals cannot expose an image or capture, even when the sender includes one.
	if refused {
		result.Kind = ResultRefused
		return result, nil
	}
	meta, exists := root["structuredContent"]
	if !exists || meta == nil {
		return result, nil
	}
	m, ok := meta.(map[string]any)
	if !ok {
		return WindowResult{}, ErrResultShape
	}
	// Unmarshal only exact known keys: encoding/json struct matching alone would
	// also accept case-insensitive aliases. Unknown additive fields are discarded.
	o := &WindowObservation{}
	for k, v := range m {
		var dst any
		switch k {
		case "pid":
			dst = &o.Target.ProcessID
		case "window_id":
			dst = &o.Target.WindowID
		case "screenshot_width":
			dst = &o.Width
		case "screenshot_height":
			dst = &o.Height
		case "screenshot_scale":
			dst = &o.ScreenshotScale
		case "screenshot_frame_valid":
			dst = &o.ScreenshotFrameValid
		case "capture_id":
			dst = &o.CaptureID
		case "snapshot_id":
			dst = &o.SnapshotID
		case "tree_markdown":
			dst = &o.TreeMarkdown
		case "degraded":
			dst = &o.Degraded
		case "truncated":
			dst = &o.Truncated
		case "elements_complete":
			dst = &o.ElementsComplete
		default:
			continue
		}
		if v == nil {
			return WindowResult{}, ErrResultShape
		}
		raw, err := json.Marshal(v)
		if err != nil || json.Unmarshal(raw, dst) != nil {
			return WindowResult{}, ErrResultShape
		}
	}
	if o.Target != request.Target {
		return WindowResult{}, ErrResultTarget
	}
	if o.Width < 0 || o.Height < 0 || (o.ScreenshotScale != nil && (*o.ScreenshotScale <= 0 || math.IsInf(*o.ScreenshotScale, 0) || math.IsNaN(*o.ScreenshotScale))) {
		return WindowResult{}, ErrResultShape
	}
	if o.Width > limits.PixelWidth || o.Height > limits.PixelHeight || (o.Height > 0 && o.Width > limits.PixelArea/o.Height) {
		return WindowResult{}, ErrResultBound
	}
	if image != nil {
		cfg, _ := png.DecodeConfig(bytes.NewReader(image))
		if (o.Width != 0 && o.Width != int64(cfg.Width)) || (o.Height != 0 && o.Height != int64(cfg.Height)) {
			return WindowResult{}, ErrResultImage
		}
		o.PNG = image
		o.ScreenshotAvailable = o.Width > 0 && o.Height > 0 && o.ScreenshotScale != nil && o.ScreenshotFrameValid != nil && *o.ScreenshotFrameValid && strings.TrimSpace(o.CaptureID) != ""
	}
	o.TreeAvailable = request.IncludeAccessibilityTree && m["tree_markdown"] != nil && strings.TrimSpace(o.SnapshotID) != ""
	result.Observation = o
	if (!request.IncludeScreenshot || o.ScreenshotAvailable) && (!request.IncludeAccessibilityTree || o.TreeAvailable) && !isTrue(o.Degraded) && !isTrue(o.Truncated) && (!request.IncludeAccessibilityTree || (o.ElementsComplete != nil && *o.ElementsComplete)) {
		result.Kind = ResultObservation
	}
	keepImage = true
	return result, nil
}
func isTrue(v *bool) bool { return v != nil && *v }

func decodePNG(s string, r WindowObservationRequest, l ResultLimits) ([]byte, error) {
	// Canonical padded standard base64 only; reject CR/LF (Go otherwise ignores
	// them). Compute exact decoded size without multiplication overflow BEFORE allocation.
	if len(s) == 0 || len(s)%4 != 0 || strings.ContainsAny(s, "\r\n") {
		return nil, ErrResultImage
	}
	n := len(s) / 4 * 3
	if strings.HasSuffix(s, "=") {
		n--
	}
	if strings.HasSuffix(s, "==") {
		n--
	}
	if n > l.ImageBytes {
		return nil, ErrResultBound
	}
	out := make([]byte, n)
	keep := false
	defer func() {
		if !keep {
			clear(out)
		}
	}()
	count, err := base64.StdEncoding.Strict().Decode(out, []byte(s))
	if err != nil || count != n {
		return nil, ErrResultImage
	}
	cfg, err := png.DecodeConfig(bytes.NewReader(out))
	if err != nil {
		return nil, ErrResultImage
	}
	w, h := int64(cfg.Width), int64(cfg.Height)
	if w <= 0 || h <= 0 || w > l.PixelWidth || h > l.PixelHeight || w > l.PixelArea/h || w > r.Limits.ImageMaxDimension || h > r.Limits.ImageMaxDimension {
		return nil, ErrResultBound
	}
	keep = true
	return out, nil
}

// Token parsing rejects duplicate keys at EVERY level, including ignored fields.
// A fixed depth ceiling prevents stack exhaustion. The caller byte cap bounds
// token/key storage; content is capped before parsing/allocating its next block.
func readResultValue(d *json.Decoder, depth, blocks int, content bool) (any, error) {
	if depth > 64 {
		return nil, ErrResultBound
	}
	t, err := d.Token()
	if err != nil {
		return nil, ErrResultShape
	}
	delim, ok := t.(json.Delim)
	if !ok {
		return t, nil
	}
	switch delim {
	case '{':
		m := make(map[string]any)
		for d.More() {
			key, err := d.Token()
			if err != nil {
				return nil, ErrResultShape
			}
			k, ok := key.(string)
			if !ok {
				return nil, ErrResultShape
			}
			if _, exists := m[k]; exists {
				return nil, ErrResultShape
			}
			value, err := readResultValue(d, depth+1, blocks, depth == 0 && k == "content")
			if err != nil {
				return nil, err
			}
			m[k] = value
		}
		if end, err := d.Token(); err != nil || end != json.Delim('}') {
			return nil, ErrResultShape
		}
		return m, nil
	case '[':
		a := make([]any, 0)
		for d.More() {
			if content && len(a) >= blocks {
				return nil, ErrResultBound
			}
			value, err := readResultValue(d, depth+1, blocks, false)
			if err != nil {
				return nil, err
			}
			a = append(a, value)
		}
		if end, err := d.Token(); err != nil || end != json.Delim(']') {
			return nil, ErrResultShape
		}
		return a, nil
	default:
		return nil, ErrResultShape
	}
}
