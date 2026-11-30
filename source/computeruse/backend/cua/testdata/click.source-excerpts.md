# Pinned public click schema and admission excerpts

Source-only inspection; not live evidence. SPDX-License-Identifier: MIT; Copyright (c) 2026 Cua AI, Inc.
Commit: `80687f6acf4be10997f1d80cd7db1cb974775d9d` (existing 0.59.1 mapping).
Bounded verbatim excerpts; line ranges refer to the pinned originals. No driver invoked.

## platform-macos/src/tools/click.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/click.rs

Lines 508–567:
```rust
fn def() -> &'static ToolDef {
    DEF.get_or_init(|| ToolDef {
        name: "click".into(),
        description: "Click a target pid. Prefer `element_token` (from get_window_state): it identifies one snapshot element, works on backgrounded, minimized or off-Space windows, and moves no cursor or focus. Use `x, y` only for canvas / video / WebGL / custom-drawn surfaces missing from the AX tree.\n\
            \n\
            - element_token: AX action path. Tokens are scoped to (pid, window_id) and stale once the window is snapshotted again.\n\
            - x, y: window-local pixels of the get_window_state screenshot, sent as CGEvent mouse events. Needs a visible window. `modifier` takes cmd/shift/option/ctrl.\n\
            \n\
            `button` defaults to left; on the AX path \"right\" maps to AXShowMenu and \"middle\" falls back to a pixel click at the element center. `action`: press (default), show_menu, pick, confirm, cancel, open, show_alternate_ui, show_default_ui; an element listing showalternateui reveals its hover-only controls with show_alternate_ui, in the background and without the pointer. `from_zoom:true` translates zoom-image pixels after a `zoom` call. Pressing a popup button opens its menu and leaves it open until an item is chosen or it is dismissed; in the background the user's front window keeps key focus meanwhile. A press on a menu button or popup button returns once its menu is in the accessibility tree (waiting up to 1 s), so the next get_window_state lists the items. To choose an option in one call use `set_value`. In the background a web `<select>` (Chrome, Electron) is not opened, because its menu would raise the browser window: the click is refused with `select_menu_would_raise_window`; use `set_value`.".into(),
        input_schema: serde_json::json!({
            "type": "object",
            // `pid` is conditionally required — needed for window/element clicks
            // but omitted for windowless `scope:"desktop"` clicks — so it is NOT
            // in `required`; the code validates it with a clear error when needed.
            // (Keeps the contract consistent across platforms; see
            // cua_driver_core::tool_schema.)
            "required": [],
            "properties": {
                "session": cua_driver_core::tool_schema::session_schema(),
                "pid":           { "type": "integer", "description": "Target process ID. Optional with element_token (it carries the pid)." },
                "window_id":     { "type": "integer", "description": "Target window ID. Omit with element_token." },
                "element_token": cua_driver_core::tool_schema::element_token_schema(),
                "capture_id": { "type": "string", "description": "Optional capture ID from get_window_state or get_desktop_state. With x,y it is consumed atomically; stale or mismatched captures are refused." },
                "x":             { "type": "number",  "description": "X in screenshot pixels (get_window_state PNG, or get_desktop_state PNG for a desktop target)." },
                "y":             { "type": "number",  "description": "Y in screenshot pixels from the image selected by target." },
                "action":        { "type": "string",  "description": "AX action: press (default), show_menu, pick, confirm, cancel, open, show_alternate_ui, show_default_ui; or an element's published custom_actions name or raw envelope. show_alternate_ui reveals hover-only controls on an element that lists it, without the pointer." },
                "button":        {
                    "type": "string",
                    "enum": ["left", "right", "middle"],
                    "description": "Mouse button. Default left."
                },
                "count":         { "type": "integer", "description": "Click count (pixel path only). Default 1." },
                "modifier": {
                    "type": "array",
                    "items": { "type": "string" },
                    "description": "Modifier keys: cmd, shift, option/alt, ctrl."
                },
                "from_zoom": {
                    "type": "boolean",
                    "description": "x and y are in the last zoom image for this pid."
                },
                "debug_image_out": {
                    "type": "string",
                    "description": "Write a screenshot with a crosshair at (x, y) to this path. Needs window_id; not with from_zoom."
                },
                "delivery_mode": {
                    "type": "string",
                    "enum": ["background", "foreground"],
                    "description": "Default \"background\" (no fronting). \"foreground\" briefly fronts the window, acts, then restores the prior app; needs window_id and is required for modified clicks. Escalate in order: AX element_token, background pixel, foreground, checking state between rungs; a click has no read-back except list-row selection."
                },
                "scope": {
                    "type": "string",
                    "enum": ["window", "desktop"],
                    "description": "Default \"window\". \"desktop\": x,y with no pid/window_id are true screen pixels from get_desktop_state."
                }
            },
            "additionalProperties": false
        }),
        read_only:   false,
        destructive: true,
```

Lines 592–620:
```rust

        // ── Window-less screen-absolute branch (scope="desktop") ──────
        // x,y given with NO pid and NO window_id → the coordinates are TRUE
        // SCREEN pixels. This is the foreground, vision-driven desktop-scope
        // path, the macOS peer of the Windows WindowFromPoint click. Gate on the
        // effective scope: under "window" return a structured
        // `desktop_scope_disabled` error (same contract as Windows) rather than
        // silently treating window-local pixels as screen pixels.
        let has_pid = args.get("pid").map(|v| !v.is_null()).unwrap_or(false);
        let has_window_id = args.get("window_id").map(|v| !v.is_null()).unwrap_or(false);
        let has_xy = args.get("x").map(|v| v.is_number()).unwrap_or(false)
            && args.get("y").map(|v| v.is_number()).unwrap_or(false);
        let capture_id = args.opt_str("capture_id");
        if capture_id.is_some() && !has_xy {
            return ToolResult::error("click.capture_id requires pixel coordinates x and y.")
                .with_structured(serde_json::json!({ "code": "invalid_arguments" }));
        }
        if has_xy && !has_pid && !has_window_id {
            // `scope` is a per-call param now (default "window"); pass
            // scope="desktop" to enable screen-absolute clicks.
            let scope = args.str_or("scope", "window");
            if scope != "desktop" {
                return ToolResult::error(
                    "click: x,y given with no pid/window_id, but scope is \"window\". \
                     Screen-absolute clicks require desktop scope. Pass scope=\"desktop\" \
                     (and use get_desktop_state with scope=\"desktop\" to read true \
                     screen pixels) first."
                        .to_string(),
                )
```

Lines 625–636:
```rust
                }));
            }
            let input = match parse_legacy_click_input(&args) {
                Ok(input) => input,
                Err(result) => return result,
            };
            let sx_shot = input.x;
            let sy_shot = input.y;
            // ── Desktop-screenshot pixels → logical screen points ──────────────
            // The vision invariant: the pixel an agent reads off the screenshot it
            // was handed is the pixel that gets clicked. `get_desktop_state`
            // returns the display at NATIVE pixels (e.g. 3024×1964 on a 2× Retina
```

Lines 741–750:
```rust
            Ok(window_id) => window_id,
            Err(error) => return error,
        };
        let x = args
            .opt_f64("x")
            .or_else(|| args.opt_i64("x").map(|i| i as f64));
        let y = args
            .opt_f64("y")
            .or_else(|| args.opt_i64("y").map(|i| i as f64));
        let action = args.str_or("action", "press");
```

Lines 772–800:
```rust
        // Surface 5: optional `button` arg, default "left" preserves legacy behaviour.
        // Pixel path: routes to left/right/middle CGEvent primitives.
        // AX path: "right" delegates to AXShowMenu (same surface as right_click);
        // "middle" has no AX equivalent and falls back to a pixel middle-click
        // at the element's screen-space center.
        let button_str = args.str_or("button", "left").to_lowercase();
        // delivery_mode: per-call ladder rung. Foreground briefly activates the
        // target for both AX and pixel paths, then restores the prior app.
        let delivery_mode = super::DeliveryMode::parse(args.opt_str("delivery_mode").as_deref());
        // Reject unknown buttons explicitly so silent left-click fall-through can't
        // mask a typo. Keep "" → default left for old clients that never sent the field.
        if !matches!(button_str.as_str(), "" | "left" | "right" | "middle") {
            return ToolResult::error(format!(
                "click: unknown button \"{button_str}\" — expected one of left, right, middle."
            ));
        }
        let button_str = if button_str.is_empty() {
            "left".to_string()
        } else {
            button_str
        };
        let count = args.u64_or("count", 1) as usize;
        let from_zoom = args.bool_or("from_zoom", false);
        let debug_image_out = args.opt_str("debug_image_out");
        let modifiers: Vec<String> = args.str_array("modifier");

        // PID-routed key transitions can look correct for one AX poll and then
        // collapse to a plain click once AppKit resolves the gesture. Refuse
        // that false-success path. The explicit foreground rung uses physical
```

Lines 1275–1285:
```rust
            // ── Pixel path ─────────────────────────────────────────────────

            if capture_id.is_some() && (from_zoom || debug_image_out.is_some()) {
                return ToolResult::error(
                    "click.capture_id is incompatible with from_zoom and debug_image_out; \
                     pass coordinates from the exact source capture directly.",
                )
                .with_structured(serde_json::json!({ "code": "invalid_arguments" }));
            }

            // debug_image_out: capture fresh screenshot, overlay crosshair BEFORE
```

Lines 1329–1354:
```rust
            if let Some(ref capture_id) = capture_id {
                let wid = match window_id {
                    Some(window_id) => window_id,
                    None => {
                        return ToolResult::error(
                            "window capture_id requires the matching pid and window_id.",
                        )
                        .with_structured(serde_json::json!({ "code": "invalid_arguments" }));
                    }
                };
                match self
                    .state
                    .capture_bindings
                    .admit_window_click(capture_id, &args, pid, wid, cx, cy)
                {
                    Ok((action_x, action_y)) => {
                        cx = action_x;
                        cy = action_y;
                    }
                    Err(refusal) => return refusal,
                }
            } else if from_zoom {
                match super::zoom_context(&self.state, &args, pid, window_id) {
                    Ok(ctx) => {
                        let (wx, wy) = ctx.zoom_to_window(cx, cy);
                        cx = wx;
```

## cua-driver-core/src/tool_args.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/tool_args.rs

Lines 41–57:
```rust
pub fn parse_typed_input<T: DeserializeOwned>(
    tool_name: &str,
    mut args: Value,
) -> Result<T, ToolResult> {
    // Public callers cannot supply reserved arguments: ingress strips them
    // before trusted session/approval context is injected. Keep that internal
    // transport metadata out of the transport-free contract types as well.
    sanitize_reserved_args(&mut args);
    serde_json::from_value(args).map_err(|error| {
        ToolResult::error(format!("{tool_name}: invalid arguments: {error}")).with_structured(
            json!({
                "code": "invalid_arguments",
                "tool": tool_name,
                "detail": error.to_string(),
            }),
        )
    })
```

Lines 84–145:
```rust
/// Keep the released desktop-coordinate wire parser independent of the SDK's
/// explicit addressing API. Native handlers still accept legacy scope/defaults.
pub fn parse_legacy_click_input(
    args: &Value,
) -> Result<cua_driver_contract::LegacyClickInput, ToolResult> {
    const FIELDS: &[&str] = &["x", "y", "target", "scope", "session", "button", "count"];
    let Some(source) = args.as_object() else {
        return parse_typed_input("click", args.clone());
    };
    let projected = source
        .iter()
        .filter(|(name, _)| FIELDS.contains(&name.as_str()))
        .map(|(name, value)| (name.clone(), value.clone()))
        .collect();
    parse_typed_input("click", Value::Object(projected))
}

/// Remove transport-reserved arguments supplied by a public caller. Trusted
/// ingress code calls this before injecting session or approval context, so a
/// tool request cannot forge underscore-prefixed transport evidence.
pub fn sanitize_reserved_args(args: &mut Value) {
    if let Some(object) = args.as_object_mut() {
        object.retain(|key, _| !key.starts_with('_'));
    }
}

/// Resolve and apply the session identity for one tool call at a trusted
/// transport boundary, returning the effective `_session_id`.
///
/// Public naming and the transport's lifecycle identity resolve
/// independently. A non-empty `session` label is mirrored into the reserved
/// `_session_id`; otherwise the transport's own session (a per-connection
/// lease or MCP HTTP session) becomes the implicit lifecycle key.
/// `_transport_session_id` always carries the transport session. Any
/// caller-supplied value for either reserved key is replaced, never trusted.
/// With neither a label nor a transport session the call stays anonymous.
pub fn apply_session_identity(args: &mut Value, transport_session: Option<&str>) -> Option<String> {
    let object = args.as_object_mut()?;
    let effective = object
        .get("session")
        .and_then(Value::as_str)
        .filter(|session| !session.is_empty())
        .or(transport_session)
        .map(str::to_owned);
    object.remove("_session_id");
    object.remove("_transport_session_id");
    if let Some(id) = &effective {
        object.insert("_session_id".to_owned(), Value::String(id.clone()));
    }
    if let Some(id) = transport_session {
        object.insert(
            "_transport_session_id".to_owned(),
            Value::String(id.to_owned()),
        );
    }
    effective
}

#[cfg(test)]
mod session_identity_tests {
    use super::apply_session_identity;
    use serde_json::json;
```

## cua-driver-core/src/tool_schema.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/tool_schema.rs

Lines 31–37:
```rust
/// `session` is an optional public lifecycle label. Uniform across every tool.
pub fn session_schema() -> Value {
    json!({
        "type": "string",
        "description": cua_driver_contract::MULTI_CALL_SESSION_DESCRIPTION
    })
}
```

## cua-driver-core/src/delivery.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/delivery.rs

Lines 16–49:
```rust
/// Input delivery modality: the agent-selected rung of the
/// best-effort-background ladder, passed per call (never a stored or
/// configured setting).
///
/// - `BackgroundPreferred` (default, `delivery_mode` omitted): inject without
///   activating or raising the target. When the platform cannot do that, the
///   tool refuses with [`background_unavailable_result`] instead of fronting,
///   unless the operator allowed a brief foreground step or `run_steps` was
///   given `foreground_fallback`.
/// - `BackgroundStrict` (explicit `"background"`): the same injection, and the
///   call opts out of every escalation: no brief foreground step and no
///   `run_steps` foreground fallback.
/// - `Foreground`: activate the target for the action. This is the agent's
///   explicit last resort.
#[derive(Copy, Clone, Debug, PartialEq, Eq, Default)]
pub enum DeliveryMode {
    #[default]
    BackgroundPreferred,
    BackgroundStrict,
    Foreground,
}

impl DeliveryMode {
    /// Parse the per-call `delivery_mode` argument. Only an explicit
    /// case-insensitive `"foreground"` fronts. An explicit `"background"` is
    /// strict; anything else, omitted, garbage or a removed legacy value
    /// (`"auto"`), is preferred background, so it never silently fronts.
    pub fn parse(arg: Option<&str>) -> Self {
        match arg {
            Some(s) if s.eq_ignore_ascii_case("foreground") => Self::Foreground,
            Some(s) if s.eq_ignore_ascii_case("background") => Self::BackgroundStrict,
            _ => Self::BackgroundPreferred,
        }
    }
```

## platform-macos/src/tools/capture_binding.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/capture_binding.rs

Lines 98–171:
```rust
    pub(super) fn admit_window_click(
        &self,
        capture_id: &str,
        args: &serde_json::Value,
        pid: i32,
        window_id: u32,
        x: f64,
        y: f64,
    ) -> Result<(f64, f64), ToolResult> {
        let target = CaptureTarget::Window {
            pid: u32::try_from(pid)
                .map_err(|_| capture_error("invalid_target", "pid is negative"))?,
            window_id: u64::from(window_id),
        };
        self.admit(capture_id, args, target, x, y)
    }

    pub(super) fn admit_desktop_click(
        &self,
        capture_id: &str,
        args: &serde_json::Value,
        x: f64,
        y: f64,
    ) -> Result<(f64, f64), ToolResult> {
        self.admit(capture_id, args, CaptureTarget::PrimaryDesktop, x, y)
    }

    fn admit(
        &self,
        capture_id: &str,
        args: &serde_json::Value,
        target: CaptureTarget,
        x: f64,
        y: f64,
    ) -> Result<(f64, f64), ToolResult> {
        let current_native_action_dimensions = live_action_dimensions(&target)?;
        self.admit_with_live_dimensions(
            capture_id,
            args,
            target,
            current_native_action_dimensions,
            x,
            y,
        )
    }

    fn admit_with_live_dimensions(
        &self,
        capture_id: &str,
        args: &serde_json::Value,
        target: CaptureTarget,
        current_native_action_dimensions: NativeActionDimensions,
        x: f64,
        y: f64,
    ) -> Result<(f64, f64), ToolResult> {
        let binding = self
            .service
            .binding_from_args(args)
            .map_err(|error| capture_error("capture_binding_failed", error))?;
        let parsed = capture_id
            .parse()
            .map_err(|error: CaptureIdParseError| capture_error(error.wire_code(), error))?;
        self.service
            .admit_action(CaptureActionRequest {
                capture_id: parsed,
                binding,
                target,
                current_native_action_dimensions,
                screenshot_x: x,
                screenshot_y: y,
            })
            .map(|admission| (admission.action_x, admission.action_y))
            .map_err(|error| capture_error(error.wire_code(), error))
    }
```

## cua-driver-core/src/capture_runtime.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/capture_runtime.rs

Lines 1–12:
```rust
// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Cua AI, Inc.

//! Public runtime facade for capture publication and capture-bound actions.

pub use crate::capture_registry::{
    admission_error_code, CaptureActionAdmission, CaptureActionError, CaptureActionRequest,
    CaptureBinding, CaptureId, CaptureIdParseError, CaptureLookupError, CapturePublication,
    CaptureService, CaptureStoreError, CaptureTarget, EncodedScreenshotDimensions,
    NativeActionDimensions, PruneOutcome, ScreenshotToActionTransform, CAPTURE_ACTION_REFUSED_CODE,
    CAPTURE_ID_INVALID_CODE,
};
```

## cua-driver-core/src/capture_registry.rs

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/capture_registry.rs

Lines 70–97:
```rust
impl FromStr for CaptureId {
    type Err = CaptureIdParseError;

    fn from_str(value: &str) -> Result<Self, Self::Err> {
        let value = value
            .strip_prefix("capture_")
            .ok_or(CaptureIdParseError::InvalidFormat)?;
        let (namespace, sequence) = value
            .split_once('_')
            .ok_or(CaptureIdParseError::InvalidFormat)?;
        if namespace.len() != 32 || sequence.len() != 16 {
            return Err(CaptureIdParseError::InvalidFormat);
        }
        let mut namespace_bytes = [0_u8; 16];
        for (index, byte) in namespace_bytes.iter_mut().enumerate() {
            *byte = u8::from_str_radix(&namespace[index * 2..index * 2 + 2], 16)
                .map_err(|_| CaptureIdParseError::InvalidFormat)?;
        }
        let sequence =
            u64::from_str_radix(sequence, 16).map_err(|_| CaptureIdParseError::InvalidFormat)?;
        Ok(Self {
            namespace: namespace_bytes,
            sequence,
        })
    }
}

#[derive(Clone, Copy, Eq, PartialEq)]
```

Lines 743–799:
```rust
    /// Admission without spending the capture: the same checks and mapping,
    /// but the capture stays usable if the action is then refused.
    fn preview_action(
        &self,
        request: CaptureActionRequest,
    ) -> Result<CaptureActionAdmission, CaptureActionError> {
        self.admit_action_with(request, false)
    }

    fn admit_action_with(
        &self,
        request: CaptureActionRequest,
        consume: bool,
    ) -> Result<CaptureActionAdmission, CaptureActionError> {
        let now = self.clock.now();
        let mut inner = self.lock_inner();
        let capture = self.resolve_locked(&mut inner, request.capture_id, &request.binding, now)?;
        if capture.target != request.target {
            return Err(CaptureLookupError::TargetMismatch.into());
        }
        if capture.native_action_dimensions != request.current_native_action_dimensions {
            return Err(CaptureActionError::NativeActionFrameMismatch);
        }
        let max_x = f64::from(capture.encoded_dimensions.width);
        let max_y = f64::from(capture.encoded_dimensions.height);
        if !request.screenshot_x.is_finite()
            || !request.screenshot_y.is_finite()
            || request.screenshot_x < 0.0
            || request.screenshot_y < 0.0
            || request.screenshot_x >= max_x
            || request.screenshot_y >= max_y
        {
            return Err(CaptureActionError::InvalidScreenshotPoint);
        }
        let (action_x, action_y) = capture
            .screenshot_to_action
            .apply(request.screenshot_x, request.screenshot_y);
        if !action_x.is_finite() || !action_y.is_finite() {
            return Err(CaptureActionError::InvalidMappedPoint);
        }
        let admission = CaptureActionAdmission {
            capture_id: capture.id,
            target: capture.target.clone(),
            action_x,
            action_y,
            native_action_dimensions: capture.native_action_dimensions,
            digest: capture.digest,
        };
        if consume {
            self.remove_capture(&mut inner, request.capture_id);
        }
        Ok(admission)
    }

    fn retire(&self, id: CaptureId, binding: &CaptureBinding) -> Result<(), CaptureLookupError> {
        let now = self.clock.now();
        let mut inner = self.lock_inner();
```

Lines 805–835:
```rust
    /// The one lookup every read, admission, and retirement shares. Refusal
    /// order: an expired entry (tombstoned on first sight) or tombstone
    /// reports `Expired`, a missing entry `Unknown`, then a foreign binding
    /// `GenerationMismatch`.
    fn resolve_locked<'a>(
        &self,
        inner: &'a mut RegistryInner,
        id: CaptureId,
        binding: &CaptureBinding,
        now: Duration,
    ) -> Result<&'a StoredCapture, CaptureLookupError> {
        if inner
            .captures
            .get(&id)
            .is_some_and(|capture| capture.expires_at <= now)
        {
            self.remove_capture(inner, id);
            self.remember_expired(inner, id);
            return Err(CaptureLookupError::Expired);
        }
        let capture = inner.captures.get(&id).ok_or_else(|| {
            if inner.expired_ids.contains(&id) {
                CaptureLookupError::Expired
            } else {
                CaptureLookupError::Unknown
            }
        })?;
        if capture.binding != *binding {
            return Err(CaptureLookupError::GenerationMismatch);
        }
        Ok(capture)
```

Lines 996–1008:
```rust
    /// Resolve trusted runtime arguments after the dispatch boundary has
    /// replaced the public session label with `_session_id`.
    pub fn binding_from_args(
        &self,
        args: &serde_json::Value,
    ) -> Result<CaptureBinding, CaptureStoreError> {
        let session_id = args
            .get("_session_id")
            .and_then(serde_json::Value::as_str)
            .filter(|value| !value.trim().is_empty())
            .ok_or(CaptureStoreError::InvalidBinding)?;
        self.current_binding(Arc::<str>::from(session_id))
    }

```

