//! Per-session input routing.
//!
//! - **Linux**: Unix domain sockets (`/tmp/streamio-input-<session_id>.sock`) → xdotool
//! - **macOS**: Unix domain sockets (`/tmp/streamio-input-<session_id>.sock`) → CGEvent

use crate::SessionManagerState;
use std::sync::Arc;
use tracing::{error, info, warn};

// ═══════════════════════════════════════════════════════════════════════════════
// Linux — Unix domain sockets → xdotool
// ═══════════════════════════════════════════════════════════════════════════════

#[cfg(target_os = "linux")]
mod linux_impl {
    use super::*;
    use std::collections::HashMap;
    use std::io::Read;
    use std::os::unix::net::UnixListener;
    use std::sync::Mutex;

    /// Maps session_id → display number for xdotool DISPLAY targeting
    static SESSION_DISPLAYS: Mutex<Option<HashMap<String, u32>>> = Mutex::new(None);

    fn displays() -> std::sync::MutexGuard<'static, Option<HashMap<String, u32>>> {
        let mut guard = SESSION_DISPLAYS.lock().unwrap();
        if guard.is_none() {
            *guard = Some(HashMap::new());
        }
        guard
    }

    pub struct InputRouterState {}

    unsafe impl Send for InputRouterState {}
    unsafe impl Sync for InputRouterState {}

    impl InputRouterState {
        pub fn spawn_session_pipe(
            self: &Arc<Self>,
            session_id: String,
            display_rect: (i32, i32, u32, u32),
        ) {
            // Store the display mapping (display_rect.index is encoded as display_index)
            // The display_index for Linux IS the Xvfb display number
            // We get it from the display_rect x position or from the session info
            let display_num = {
                // Display number = first element in display_rect.0 if independent Xvfb
                // For Xvfb, each display is :N so coordinates are always (0,0)
                // We need to pass the display number separately
                // For now, extract from the session_displays map set during session creation
                let guard = displays();
                guard.as_ref().unwrap().get(&session_id).copied().unwrap_or(10)
            };

            let sid = session_id.clone();
            std::thread::spawn(move || {
                run_session_pipe(&sid, display_num, display_rect);
            });
        }
    }

    /// Register a session's display number (called from api.rs during session creation)
    pub fn register_session_display(session_id: &str, display_num: u32) {
        let mut guard = displays();
        guard.as_mut().unwrap().insert(session_id.to_string(), display_num);
    }

    fn run_session_pipe(
        session_id: &str,
        display_num: u32,
        _display_rect: (i32, i32, u32, u32),
    ) {
        let sock_path = format!("/tmp/streamio-input-{}.sock", session_id);
        // Clean up stale socket
        let _ = std::fs::remove_file(&sock_path);

        let listener = match UnixListener::bind(&sock_path) {
            Ok(l) => l,
            Err(e) => {
                error!("Failed to bind Unix socket {}: {}", sock_path, e);
                return;
            }
        };

        // Allow the session user to connect
        let _ = std::process::Command::new("chmod")
            .args(["777", &sock_path])
            .output();

        info!(
            "Session {} input socket ready: {} (DISPLAY=:{})",
            session_id, sock_path, display_num
        );

        let display_env = format!(":{}", display_num);

        loop {
            match listener.accept() {
                Ok((mut stream, _)) => {
                    info!("Session {} backend connected to input socket", session_id);
                    let mut msg_count = 0u32;

                    loop {
                        // Read 4-byte length prefix
                        let mut len_buf = [0u8; 4];
                        if stream.read_exact(&mut len_buf).is_err() {
                            break;
                        }
                        let msg_len = u32::from_le_bytes(len_buf) as usize;
                        if msg_len > 65536 {
                            break;
                        }

                        // Read message body
                        let mut msg_buf = vec![0u8; msg_len];
                        if stream.read_exact(&mut msg_buf).is_err() {
                            break;
                        }

                        match serde_json::from_slice::<streamio_types::InputEvent>(&msg_buf) {
                            Ok(event) => {
                                handle_event_xdotool(&display_env, event);
                            }
                            Err(e) => {
                                warn!("Session {} JSON parse error: {}", session_id, e);
                            }
                        }
                        msg_count += 1;
                    }

                    info!(
                        "Session {} backend disconnected ({} messages)",
                        session_id, msg_count
                    );
                }
                Err(e) => {
                    error!("Accept failed on session {} socket: {}", session_id, e);
                    std::thread::sleep(std::time::Duration::from_millis(100));
                }
            }
        }
    }

    fn handle_event_xdotool(display_env: &str, event: streamio_types::InputEvent) {
        match event {
            streamio_types::InputEvent::MouseMove { x, y } => {
                let _ = std::process::Command::new("xdotool")
                    .env("DISPLAY", display_env)
                    .args(["mousemove", "--", &x.to_string(), &y.to_string()])
                    .output();
            }
            streamio_types::InputEvent::MouseDown { button, x, y } => {
                let btn = match button {
                    0 => "1", 1 => "2", 2 => "3", _ => "1",
                };
                let _ = std::process::Command::new("xdotool")
                    .env("DISPLAY", display_env)
                    .args(["mousemove", "--", &x.to_string(), &y.to_string()])
                    .output();
                let _ = std::process::Command::new("xdotool")
                    .env("DISPLAY", display_env)
                    .args(["mousedown", btn])
                    .output();
            }
            streamio_types::InputEvent::MouseUp { button, x, y } => {
                let btn = match button {
                    0 => "1", 1 => "2", 2 => "3", _ => "1",
                };
                let _ = std::process::Command::new("xdotool")
                    .env("DISPLAY", display_env)
                    .args(["mousemove", "--", &x.to_string(), &y.to_string()])
                    .output();
                let _ = std::process::Command::new("xdotool")
                    .env("DISPLAY", display_env)
                    .args(["mouseup", btn])
                    .output();
            }
            streamio_types::InputEvent::Scroll { dx: _, dy } => {
                if dy > 0.0 {
                    let clicks = (dy.abs() / 1.0).max(1.0) as u32;
                    for _ in 0..clicks {
                        let _ = std::process::Command::new("xdotool")
                            .env("DISPLAY", display_env)
                            .args(["click", "5"]) // scroll down
                            .output();
                    }
                } else if dy < 0.0 {
                    let clicks = (dy.abs() / 1.0).max(1.0) as u32;
                    for _ in 0..clicks {
                        let _ = std::process::Command::new("xdotool")
                            .env("DISPLAY", display_env)
                            .args(["click", "4"]) // scroll up
                            .output();
                    }
                }
            }
            streamio_types::InputEvent::KeyDown { key, code, .. } => {
                if let Some(xdotool_key) = map_key_xdotool(&key, &code) {
                    let _ = std::process::Command::new("xdotool")
                        .env("DISPLAY", display_env)
                        .args(["keydown", &xdotool_key])
                        .output();
                }
            }
            streamio_types::InputEvent::KeyUp { key, code, .. } => {
                if let Some(xdotool_key) = map_key_xdotool(&key, &code) {
                    let _ = std::process::Command::new("xdotool")
                        .env("DISPLAY", display_env)
                        .args(["keyup", &xdotool_key])
                        .output();
                }
            }
        }
    }

    fn map_key_xdotool(key: &str, code: &str) -> Option<String> {
        // Map JavaScript key names to xdotool/X11 keysym names
        match key {
            "Enter" => Some("Return".to_string()),
            "Backspace" => Some("BackSpace".to_string()),
            "Tab" => Some("Tab".to_string()),
            "Escape" => Some("Escape".to_string()),
            " " => Some("space".to_string()),
            "Shift" => Some("Shift_L".to_string()),
            "Control" => Some("Control_L".to_string()),
            "Alt" => Some("Alt_L".to_string()),
            "Meta" => Some("Super_L".to_string()),
            "CapsLock" => Some("Caps_Lock".to_string()),
            "ArrowUp" => Some("Up".to_string()),
            "ArrowDown" => Some("Down".to_string()),
            "ArrowLeft" => Some("Left".to_string()),
            "ArrowRight" => Some("Right".to_string()),
            "Delete" => Some("Delete".to_string()),
            "Insert" => Some("Insert".to_string()),
            "Home" => Some("Home".to_string()),
            "End" => Some("End".to_string()),
            "PageUp" => Some("Prior".to_string()),
            "PageDown" => Some("Next".to_string()),
            "F1" => Some("F1".to_string()),
            "F2" => Some("F2".to_string()),
            "F3" => Some("F3".to_string()),
            "F4" => Some("F4".to_string()),
            "F5" => Some("F5".to_string()),
            "F6" => Some("F6".to_string()),
            "F7" => Some("F7".to_string()),
            "F8" => Some("F8".to_string()),
            "F9" => Some("F9".to_string()),
            "F10" => Some("F10".to_string()),
            "F11" => Some("F11".to_string()),
            "F12" => Some("F12".to_string()),
            _ => {
                // For single printable characters, use the key directly
                if key.len() == 1 {
                    Some(key.to_string())
                } else {
                    // Try the code field (e.g., "KeyA" → "a")
                    if code.starts_with("Key") {
                        Some(code[3..].to_lowercase())
                    } else if code.starts_with("Digit") {
                        Some(code[5..].to_string())
                    } else {
                        warn!("Unknown key: key={}, code={}", key, code);
                        None
                    }
                }
            }
        }
    }

    pub async fn start(_sm_state: Arc<SessionManagerState>) -> Arc<InputRouterState> {
        info!("Input router initialized (Linux, xdotool-based)");
        Arc::new(InputRouterState {})
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
// macOS — Unix domain sockets → CoreGraphics events
// ═══════════════════════════════════════════════════════════════════════════════

#[cfg(target_os = "macos")]
mod macos_impl {
    use super::*;
    use std::io::Read;
    use std::os::unix::net::UnixListener;

    pub struct InputRouterState {}

    unsafe impl Send for InputRouterState {}
    unsafe impl Sync for InputRouterState {}

    impl InputRouterState {
        pub fn spawn_session_pipe(
            self: &Arc<Self>,
            session_id: String,
            display_rect: (i32, i32, u32, u32),
        ) {
            std::thread::spawn(move || {
                run_session_pipe(&session_id, display_rect);
            });
        }
    }

    // CoreGraphics FFI
    type CGEventRef = *mut std::ffi::c_void;
    type CGEventSourceRef = *mut std::ffi::c_void;
    type CGEventType = u32;
    type CGMouseButton = u32;

    const KCG_EVENT_LEFT_MOUSE_DOWN: CGEventType = 1;
    const KCG_EVENT_LEFT_MOUSE_UP: CGEventType = 2;
    const KCG_EVENT_RIGHT_MOUSE_DOWN: CGEventType = 3;
    const KCG_EVENT_RIGHT_MOUSE_UP: CGEventType = 4;
    const KCG_EVENT_MOUSE_MOVED: CGEventType = 5;
    const KCG_EVENT_SCROLL_WHEEL: CGEventType = 22;
    const KCG_EVENT_KEY_DOWN: CGEventType = 10;
    const KCG_EVENT_KEY_UP: CGEventType = 11;

    const KCG_MOUSE_BUTTON_LEFT: CGMouseButton = 0;
    const KCG_MOUSE_BUTTON_RIGHT: CGMouseButton = 1;

    const KCG_HID_EVENT_TAP: u32 = 0;

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct CGPoint {
        x: f64,
        y: f64,
    }

    #[link(name = "CoreGraphics", kind = "framework")]
    extern "C" {
        fn CGEventCreateMouseEvent(
            source: CGEventSourceRef,
            event_type: CGEventType,
            mouse_pos: CGPoint,
            button: CGMouseButton,
        ) -> CGEventRef;
        fn CGEventCreateKeyboardEvent(
            source: CGEventSourceRef,
            keycode: u16,
            key_down: bool,
        ) -> CGEventRef;
        fn CGEventCreateScrollWheelEvent(
            source: CGEventSourceRef,
            units: u32,
            count: u32,
            delta1: i32,
        ) -> CGEventRef;
        fn CGEventPost(tap: u32, event: CGEventRef);
    }

    #[link(name = "CoreFoundation", kind = "framework")]
    extern "C" {
        fn CFRelease(cf: *mut std::ffi::c_void);
    }

    fn run_session_pipe(
        session_id: &str,
        display_rect: (i32, i32, u32, u32),
    ) {
        let sock_path = format!("/tmp/streamio-input-{}.sock", session_id);
        let _ = std::fs::remove_file(&sock_path);

        let listener = match UnixListener::bind(&sock_path) {
            Ok(l) => l,
            Err(e) => {
                error!("Failed to bind Unix socket {}: {}", sock_path, e);
                return;
            }
        };

        let _ = std::process::Command::new("chmod")
            .args(["777", &sock_path])
            .output();

        info!("Session {} input socket ready: {}", session_id, sock_path);
        let (dx, dy, _dw, _dh) = display_rect;

        loop {
            match listener.accept() {
                Ok((mut stream, _)) => {
                    info!("Session {} backend connected to input socket", session_id);
                    let mut msg_count = 0u32;

                    loop {
                        let mut len_buf = [0u8; 4];
                        if stream.read_exact(&mut len_buf).is_err() { break; }
                        let msg_len = u32::from_le_bytes(len_buf) as usize;
                        if msg_len > 65536 { break; }
                        let mut msg_buf = vec![0u8; msg_len];
                        if stream.read_exact(&mut msg_buf).is_err() { break; }

                        match serde_json::from_slice::<streamio_types::InputEvent>(&msg_buf) {
                            Ok(event) => handle_event_cg(event, dx, dy),
                            Err(e) => warn!("Session {} JSON parse error: {}", session_id, e),
                        }
                        msg_count += 1;
                    }

                    info!("Session {} backend disconnected ({} messages)", session_id, msg_count);
                }
                Err(e) => {
                    error!("Accept failed: {}", e);
                    std::thread::sleep(std::time::Duration::from_millis(100));
                }
            }
        }
    }

    fn handle_event_cg(event: streamio_types::InputEvent, dx: i32, dy: i32) {
        unsafe {
            match event {
                streamio_types::InputEvent::MouseMove { x, y } => {
                    let point = CGPoint { x: (x + dx) as f64, y: (y + dy) as f64 };
                    let ev = CGEventCreateMouseEvent(
                        std::ptr::null_mut(), KCG_EVENT_MOUSE_MOVED, point, KCG_MOUSE_BUTTON_LEFT,
                    );
                    if !ev.is_null() {
                        CGEventPost(KCG_HID_EVENT_TAP, ev);
                        CFRelease(ev);
                    }
                }
                streamio_types::InputEvent::MouseDown { button, x, y } => {
                    let point = CGPoint { x: (x + dx) as f64, y: (y + dy) as f64 };
                    let (evt_type, btn) = match button {
                        2 => (KCG_EVENT_RIGHT_MOUSE_DOWN, KCG_MOUSE_BUTTON_RIGHT),
                        _ => (KCG_EVENT_LEFT_MOUSE_DOWN, KCG_MOUSE_BUTTON_LEFT),
                    };
                    let ev = CGEventCreateMouseEvent(std::ptr::null_mut(), evt_type, point, btn);
                    if !ev.is_null() {
                        CGEventPost(KCG_HID_EVENT_TAP, ev);
                        CFRelease(ev);
                    }
                }
                streamio_types::InputEvent::MouseUp { button, x, y } => {
                    let point = CGPoint { x: (x + dx) as f64, y: (y + dy) as f64 };
                    let (evt_type, btn) = match button {
                        2 => (KCG_EVENT_RIGHT_MOUSE_UP, KCG_MOUSE_BUTTON_RIGHT),
                        _ => (KCG_EVENT_LEFT_MOUSE_UP, KCG_MOUSE_BUTTON_LEFT),
                    };
                    let ev = CGEventCreateMouseEvent(std::ptr::null_mut(), evt_type, point, btn);
                    if !ev.is_null() {
                        CGEventPost(KCG_HID_EVENT_TAP, ev);
                        CFRelease(ev);
                    }
                }
                streamio_types::InputEvent::Scroll { dx: _, dy: scroll_dy } => {
                    let delta = -(scroll_dy as i32);
                    let ev = CGEventCreateScrollWheelEvent(
                        std::ptr::null_mut(), 0, 1, delta,
                    );
                    if !ev.is_null() {
                        CGEventPost(KCG_HID_EVENT_TAP, ev);
                        CFRelease(ev);
                    }
                }
                streamio_types::InputEvent::KeyDown { key, .. } => {
                    if let Some(keycode) = map_key_macos(&key) {
                        let ev = CGEventCreateKeyboardEvent(std::ptr::null_mut(), keycode, true);
                        if !ev.is_null() {
                            CGEventPost(KCG_HID_EVENT_TAP, ev);
                            CFRelease(ev);
                        }
                    }
                }
                streamio_types::InputEvent::KeyUp { key, .. } => {
                    if let Some(keycode) = map_key_macos(&key) {
                        let ev = CGEventCreateKeyboardEvent(std::ptr::null_mut(), keycode, false);
                        if !ev.is_null() {
                            CGEventPost(KCG_HID_EVENT_TAP, ev);
                            CFRelease(ev);
                        }
                    }
                }
            }
        }
    }

    fn map_key_macos(key: &str) -> Option<u16> {
        // macOS virtual keycodes
        match key {
            "a" | "A" => Some(0x00), "s" | "S" => Some(0x01), "d" | "D" => Some(0x02),
            "f" | "F" => Some(0x03), "h" | "H" => Some(0x04), "g" | "G" => Some(0x05),
            "z" | "Z" => Some(0x06), "x" | "X" => Some(0x07), "c" | "C" => Some(0x08),
            "v" | "V" => Some(0x09), "b" | "B" => Some(0x0B), "q" | "Q" => Some(0x0C),
            "w" | "W" => Some(0x0D), "e" | "E" => Some(0x0E), "r" | "R" => Some(0x0F),
            "y" | "Y" => Some(0x10), "t" | "T" => Some(0x11), "1" | "!" => Some(0x12),
            "2" | "@" => Some(0x13), "3" | "#" => Some(0x14), "4" | "$" => Some(0x15),
            "6" | "^" => Some(0x16), "5" | "%" => Some(0x17), "=" | "+" => Some(0x18),
            "9" | "(" => Some(0x19), "7" | "&" => Some(0x1A), "-" | "_" => Some(0x1B),
            "8" | "*" => Some(0x1C), "0" | ")" => Some(0x1D), "]" | "}" => Some(0x1E),
            "o" | "O" => Some(0x1F), "u" | "U" => Some(0x20), "[" | "{" => Some(0x21),
            "i" | "I" => Some(0x22), "p" | "P" => Some(0x23), "l" | "L" => Some(0x25),
            "j" | "J" => Some(0x26), "'" | "\"" => Some(0x27), "k" | "K" => Some(0x28),
            ";" | ":" => Some(0x29), "\\" | "|" => Some(0x2A), "," | "<" => Some(0x2B),
            "/" | "?" => Some(0x2C), "n" | "N" => Some(0x2D), "m" | "M" => Some(0x2E),
            "." | ">" => Some(0x2F), "`" | "~" => Some(0x32),
            " " => Some(0x31),
            "Enter" => Some(0x24),
            "Tab" => Some(0x30),
            "Backspace" => Some(0x33),
            "Escape" => Some(0x35),
            "Shift" => Some(0x38),
            "CapsLock" => Some(0x39),
            "Alt" => Some(0x3A),
            "Control" => Some(0x3B),
            "Meta" => Some(0x37),
            "ArrowUp" => Some(0x7E),
            "ArrowDown" => Some(0x7D),
            "ArrowLeft" => Some(0x7B),
            "ArrowRight" => Some(0x7C),
            "Delete" => Some(0x75),
            "Home" => Some(0x73),
            "End" => Some(0x77),
            "PageUp" => Some(0x74),
            "PageDown" => Some(0x79),
            "F1" => Some(0x7A), "F2" => Some(0x78), "F3" => Some(0x63),
            "F4" => Some(0x76), "F5" => Some(0x60), "F6" => Some(0x61),
            "F7" => Some(0x62), "F8" => Some(0x64), "F9" => Some(0x65),
            "F10" => Some(0x6D), "F11" => Some(0x67), "F12" => Some(0x6F),
            _ => None,
        }
    }

    pub async fn start(_sm_state: Arc<SessionManagerState>) -> Arc<InputRouterState> {
        info!("Input router initialized (macOS, CGEvent-based)");
        Arc::new(InputRouterState {})
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
// Public API
// ═══════════════════════════════════════════════════════════════════════════════

#[cfg(target_os = "linux")]
pub use linux_impl::InputRouterState;
#[cfg(target_os = "macos")]
pub use macos_impl::InputRouterState;

#[cfg(target_os = "linux")]
pub use linux_impl::register_session_display;

pub async fn start(sm_state: Arc<SessionManagerState>) -> Arc<InputRouterState> {
    #[cfg(target_os = "linux")]
    { linux_impl::start(sm_state).await }
    #[cfg(target_os = "macos")]
    { macos_impl::start(sm_state).await }
}
