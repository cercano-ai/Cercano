# Pinned type_text construction and bounded fallback audit

Source-only, commit `80687f6acf4be10997f1d80cd7db1cb974775d9d`.
SPDX-License-Identifier: MIT; Copyright (c) 2026 Cua AI, Inc.

## platform-macos/src/tools/type_text.rs, lines 63–64

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/type_text.rs

```rust
    DEF.get_or_init(|| ToolDef {
        name: "type_text".into(),
```

## platform-macos/src/tools/type_text.rs, lines 68–96

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/type_text.rs

```rust
        input_schema: serde_json::json!({
            "type": "object",
            "required": ["text"],
            "properties": {
                "session": cua_driver_core::tool_schema::session_schema(),
                "pid":  { "type": "integer", "description": "Target process ID." },
                "text": { "type": "string",  "description": "Text to insert." },
                "window_id": {
                    "type": "integer",
                    "description": "Window ID. Omit with element_token."
                },
                "element_token": cua_driver_core::tool_schema::element_token_schema(),
                "x": { "type": "number", "description": "Screenshot-pixel X of the field (get_window_state PNG, as in click). With y and no element_token, pixel-clicks to focus, then types." },
                "y": { "type": "number", "description": "Screenshot-pixel Y (see x)." },
                "delay_ms": {
                    "type": "integer",
                    "minimum": 0,
                    "maximum": 200,
                    "description": "Ms between characters in the CGEvent fallback. Default 0: characters go in batched key events, fast. Set a positive value for one paced key per character (debounced search boxes)."
                },
                "scope": { "type": "string", "enum": ["window", "desktop"], "default": "window", "description": "\"desktop\" with no pid/window_id types into the frontmost app." },
                "delivery_mode": {
                    "type": "string",
                    "enum": ["background", "foreground"],
                    "description": "Default \"background\": AX insert, then CGEvent keys, no focus steal. \"foreground\": front the window, type, restore; last resort for surfaces (WhatsApp/Catalyst) where background keys do not land."
                }
            },
            "additionalProperties": false
        }),
```

## platform-macos/src/tools/type_text.rs, lines 193–205

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/type_text.rs

```rust
        let pid = match super::target_pid(&self.state, &args) {
            Ok(v) => v,
            Err(e) => return e,
        };
        let text_raw = match args.require_str("text") {
            Ok(v) => v,
            Err(e) => return e,
        };
        // Strip trailing agent-protocol closing tags — see
        // cua_driver_core::text_sanitize docs for rationale.
        let text = cua_driver_core::text_sanitize::strip_trailing_agent_protocol_tags(&text_raw)
            .into_owned();
        let window_id_arg = args.opt_u64("window_id");
```

## platform-macos/src/tools/type_text.rs, lines 215–216

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/type_text.rs

```rust
        let delay_ms = args.u64_or("delay_ms", DEFAULT_DELAY_MS);
        let delivery_mode = super::DeliveryMode::parse(args.opt_str("delivery_mode").as_deref());
```

## platform-macos/src/tools/type_text.rs, lines 883–883

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/type_text.rs

```rust
const DEFAULT_DELAY_MS: u64 = 0;
```

## cua-driver-core/src/tool_args.rs, lines 462–467

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/tool_args.rs

```rust
    fn require_str(&self, name: &str) -> Result<String, ToolResult> {
        self.get(name)
            .and_then(|v| v.as_str())
            .map(str::to_owned)
            .ok_or_else(|| missing("string", name))
    }
```

## platform-macos/src/input/keyboard.rs, lines 102–136

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/input/keyboard.rs

```rust
fn control_key_for_char(ch: char) -> Option<u16> {
    match ch {
        '\n' | '\r' => key_name_to_code("return").ok(),
        '\t' => key_name_to_code("tab").ok(),
        _ => None,
    }
}

/// The down/up pair that types `ch`: its control key when it has one,
/// otherwise a Unicode payload on key code 0. Flags are always zero: Chrome
/// reads the flags field to infer modifier state, and without this an
/// uppercase char (e.g. 'E') is seen as Shift+e and the modifier leaks into
/// the next character (Swift fix: event.flags = []).
fn char_key_events(source: &CGEventSource, ch: char) -> anyhow::Result<(CGEvent, CGEvent)> {
    match control_key_for_char(ch) {
        Some(code) => key_events(source, code, None),
        None => key_events(source, 0, Some(ch.encode_utf8(&mut [0; 4]))),
    }
}

fn key_events(
    source: &CGEventSource,
    key_code: u16,
    payload: Option<&str>,
) -> anyhow::Result<(CGEvent, CGEvent)> {
    let make = |down: bool| -> anyhow::Result<CGEvent> {
        let event = CGEvent::new_keyboard_event(source.clone(), key_code, down)
            .map_err(|_| anyhow::anyhow!("CGEvent keyboard event failed"))?;
        if let Some(payload) = payload {
            event.set_string(payload);
        }
        event.set_flags(CGEventFlags::CGEventFlagNull);
        Ok(event)
    };
    Ok((make(true)?, make(false)?))
```

## platform-macos/src/input/keyboard.rs, lines 232–278

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/input/keyboard.rs

```rust
pub fn type_text_while(
    pid: i32,
    text: &str,
    inter_char_delay_ms: u64,
    mut may_send: impl FnMut() -> bool,
) -> anyhow::Result<usize> {
    let source = CGEventSource::new(CGEventSourceStateID::HIDSystemState)
        .map_err(|_| anyhow::anyhow!("CGEventSource::new failed"))?;
    let mut sent = 0;
    if inter_char_delay_ms == 0 {
        for chunk in plan_chunks(text) {
            if !may_send() {
                return Ok(sent);
            }
            let (down, up, chars) = match chunk {
                TypingChunk::Text(run) => {
                    let (down, up) = key_events(&source, 0, Some(run))?;
                    (down, up, run.chars().count())
                }
                TypingChunk::Control(ch) => {
                    let (down, up) = char_key_events(&source, ch)?;
                    (down, up, 1)
                }
            };
            post_keyboard_event(pid, &down);
            key_gap_sleep();
            post_keyboard_event(pid, &up);
            key_gap_sleep();
            sent += chars;
        }
        return Ok(sent);
    }

    for ch in text.chars() {
        if !may_send() {
            return Ok(sent);
        }
        let (down, up) = char_key_events(&source, ch)?;
        post_keyboard_event(pid, &down);
        key_gap_sleep();
        post_keyboard_event(pid, &up);
        // Additional inter-character delay on top of the internal key gap.
        std::thread::sleep(std::time::Duration::from_millis(inter_char_delay_ms));
        sent += 1;
    }
    Ok(sent)
}
```

## platform-macos/src/input/keyboard.rs, lines 802–810

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/input/keyboard.rs

```rust
/// Post a keyboard event to `pid` via SLEventPostToPid (with auth message for
/// Chromium/Electron support) or fall back to CGEvent::post_to_pid.
pub(super) fn post_keyboard_event(pid: i32, event: &CGEvent) {
    let event_ptr = event.as_ptr() as *mut std::ffi::c_void;
    // attachAuthMessage = true: required for Chromium keyboard on macOS 14+.
    if !crate::input::skylight::post_to_pid(pid as libc::pid_t, event_ptr, true) {
        event.post_to_pid(pid as libc::pid_t);
    }
}
```

## platform-macos/src/input/skylight.rs, lines 658–701

https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/input/skylight.rs

```rust
/// Post `event_ptr` (raw `CGEventRef`) to `pid` via `SLEventPostToPid`.
///
/// `attach_auth_message`: pass `true` for keyboard events (Chromium path),
/// `false` for mouse events (see Swift doc comment on `postToPid`).
///
/// Returns `true` when `SLEventPostToPid` resolved and the post was attempted.
/// Returns `false` when the SPI is absent — caller falls back to `CGEvent::post_to_pid`.
pub(super) fn post_to_pid(pid: pid_t, event_ptr: *mut c_void, attach_auth_message: bool) -> bool {
    let post_fn = match post_to_pid_fn() {
        Some(f) => f,
        None => return false,
    };

    if attach_auth_message {
        // Build and attach SLSEventAuthenticationMessage.
        //
        // macOS 14 (Sonoma) compatibility: the class exists on macOS 14 but
        // `messageWithEventRecord:pid:version:` was added in macOS 15. Guard
        // with `class_respondsToSelector` (a `!sel.is_null()` check is not
        // enough — `sel_registerName` interns any name); when the selector is
        // absent we skip the auth envelope and fall through to the plain
        // `SLEventPostToPid` below. Chromium-class targets may not receive the
        // event on macOS 14, but the daemon no longer crashes. See #1503.
        let cls = objc_class(c"SLSEventAuthenticationMessage");
        let sel = sel_register(c"messageWithEventRecord:pid:version:");
        let factory = factory_msg_send_fn();

        if class_responds_to_selector(cls, sel) {
            if let Some(factory_fn) = factory {
                let record = unsafe { extract_event_record(event_ptr) };
                if !record.is_null() {
                    let msg = unsafe { factory_fn(cls, sel, record, pid as c_int, 0u32) };
                    if !msg.is_null() {
                        if let Some(set_auth) = set_auth_msg_fn() {
                            unsafe { set_auth(event_ptr, msg) };
                        }
                    }
                }
            }
        }
    }

    unsafe { post_fn(pid, event_ptr) };
    true
```
