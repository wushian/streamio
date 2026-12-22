//! Virtual display management.
//!
//! - **Linux**: Per-session Xvfb (headless X server) on unique DISPLAY numbers
//! - **macOS**: CoreGraphics display enumeration (virtual display creation is limited)

use anyhow::{anyhow, Result};
use tracing::{info, warn};

/// Information about a display in the virtual desktop.
#[derive(Debug, Clone)]
pub struct DisplayRect {
    pub index: u32,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
}

// ═══════════════════════════════════════════════════════════════════════════════
// Linux — Xvfb per-session virtual X server
// ═══════════════════════════════════════════════════════════════════════════════

#[cfg(target_os = "linux")]
mod linux_impl {
    use super::*;
    use std::collections::HashMap;
    use std::sync::Mutex;

    /// Tracks display_number → Xvfb child PID. Start at :10 to avoid real X sessions.
    static XVFB_PROCS: Mutex<Option<HashMap<u32, u32>>> = Mutex::new(None);
    static NEXT_DISPLAY: Mutex<u32> = Mutex::new(10);

    fn procs() -> std::sync::MutexGuard<'static, Option<HashMap<u32, u32>>> {
        let mut guard = XVFB_PROCS.lock().unwrap();
        if guard.is_none() {
            *guard = Some(HashMap::new());
        }
        guard
    }

    pub fn enumerate_displays() -> Vec<DisplayRect> {
        let guard = procs();
        let map = guard.as_ref().unwrap();
        map.keys()
            .map(|&display_num| {
                // Each Xvfb display is an independent screen at (0,0)
                // Resolution was set at creation time; query it via xdpyinfo if needed
                DisplayRect {
                    index: display_num,
                    x: 0,
                    y: 0,
                    width: 1920, // default, actual size tracked elsewhere
                    height: 1080,
                }
            })
            .collect()
    }

    pub fn create_display(
        _display_ctl_path: &str,
        width: u32,
        height: u32,
        _refresh_hz: u32,
    ) -> Result<u32> {
        let display_num = {
            let mut next = NEXT_DISPLAY.lock().unwrap();
            let num = *next;
            *next += 1;
            num
        };

        // Launch Xvfb on this display number
        let screen_spec = format!("{}x{}x24", width, height);
        let display_str = format!(":{}", display_num);

        let child = std::process::Command::new("Xvfb")
            .args([
                &display_str,
                "-screen",
                "0",
                &screen_spec,
                "-ac",         // disable access control
                "-nolisten",
                "tcp",         // security: no TCP
                "+extension",
                "GLX",         // enable GLX for GPU apps
            ])
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map_err(|e| anyhow!("Failed to launch Xvfb: {} (is xvfb installed?)", e))?;

        let pid = child.id();
        info!(
            "Created Xvfb display :{} ({}x{}, pid={})",
            display_num, width, height, pid
        );

        // Wait briefly for Xvfb to start
        std::thread::sleep(std::time::Duration::from_millis(200));

        // Verify it's running
        let alive = std::path::Path::new(&format!("/tmp/.X{}-lock", display_num)).exists();
        if !alive {
            warn!("Xvfb :{} may not have started (no lock file)", display_num);
        }

        {
            let mut guard = procs();
            guard.as_mut().unwrap().insert(display_num, pid);
        }

        Ok(display_num)
    }

    pub fn destroy_display(_display_ctl_path: &str, display_id: u32) -> Result<()> {
        let pid = {
            let mut guard = procs();
            guard.as_mut().unwrap().remove(&display_id)
        };

        if let Some(pid) = pid {
            // Kill the Xvfb process
            let _ = std::process::Command::new("kill")
                .arg(pid.to_string())
                .output();
            info!("Destroyed Xvfb display :{} (pid={})", display_id, pid);
        } else {
            warn!("No Xvfb found for display :{}", display_id);
        }

        // Clean up lock file
        let lock = format!("/tmp/.X{}-lock", display_id);
        let _ = std::fs::remove_file(&lock);

        Ok(())
    }

    pub fn extend_desktop() -> Result<()> {
        // No-op on Linux — each Xvfb is an independent display
        Ok(())
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
// macOS — CoreGraphics display enumeration
// ═══════════════════════════════════════════════════════════════════════════════

#[cfg(target_os = "macos")]
mod macos_impl {
    use super::*;
    use std::sync::Mutex;

    static NEXT_DISPLAY: Mutex<u32> = Mutex::new(1);

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct CGRect {
        origin_x: f64,
        origin_y: f64,
        size_width: f64,
        size_height: f64,
    }

    #[link(name = "CoreGraphics", kind = "framework")]
    extern "C" {
        fn CGGetActiveDisplayList(
            max_displays: u32,
            active_displays: *mut u32,
            display_count: *mut u32,
        ) -> i32;
        fn CGDisplayBounds(display: u32) -> CGRect;
    }

    pub fn enumerate_displays() -> Vec<DisplayRect> {
        let mut display_ids = [0u32; 32];
        let mut count: u32 = 0;

        let err = unsafe {
            CGGetActiveDisplayList(32, display_ids.as_mut_ptr(), &mut count)
        };

        if err != 0 {
            warn!("CGGetActiveDisplayList failed: {}", err);
            return vec![];
        }

        (0..count as usize)
            .map(|i| {
                let bounds = unsafe { CGDisplayBounds(display_ids[i]) };
                DisplayRect {
                    index: i as u32,
                    x: bounds.origin_x as i32,
                    y: bounds.origin_y as i32,
                    width: bounds.size_width as u32,
                    height: bounds.size_height as u32,
                }
            })
            .collect()
    }

    pub fn create_display(
        _display_ctl_path: &str,
        width: u32,
        height: u32,
        _refresh_hz: u32,
    ) -> Result<u32> {
        // macOS doesn't support programmatic virtual display creation easily.
        // CGVirtualDisplay is available on macOS 14+ but requires entitlements.
        // For now, return the next display index — works for single-display setups
        // or when using external virtual display tools (BetterDisplay, etc.)
        let display_num = {
            let mut next = NEXT_DISPLAY.lock().unwrap();
            let num = *next;
            *next += 1;
            num
        };

        info!(
            "macOS display #{} allocated ({}x{}) — use BetterDisplay or CGVirtualDisplay for actual virtual displays",
            display_num, width, height
        );

        Ok(display_num)
    }

    pub fn destroy_display(_display_ctl_path: &str, display_id: u32) -> Result<()> {
        info!("macOS display #{} released", display_id);
        Ok(())
    }

    pub fn extend_desktop() -> Result<()> {
        // No-op on macOS
        Ok(())
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
// Public API — delegates to platform implementation
// ═══════════════════════════════════════════════════════════════════════════════

pub fn enumerate_displays() -> Vec<DisplayRect> {
    #[cfg(target_os = "linux")]
    { linux_impl::enumerate_displays() }
    #[cfg(target_os = "macos")]
    { macos_impl::enumerate_displays() }
}

pub fn get_display_rect(display_index: u32) -> Option<DisplayRect> {
    enumerate_displays()
        .into_iter()
        .find(|d| d.index == display_index)
}

pub fn create_display(
    display_ctl_path: &str,
    width: u32,
    height: u32,
    refresh_hz: u32,
) -> Result<u32> {
    #[cfg(target_os = "linux")]
    { linux_impl::create_display(display_ctl_path, width, height, refresh_hz) }
    #[cfg(target_os = "macos")]
    { macos_impl::create_display(display_ctl_path, width, height, refresh_hz) }
}

pub fn destroy_display(display_ctl_path: &str, display_id: u32) -> Result<()> {
    #[cfg(target_os = "linux")]
    { linux_impl::destroy_display(display_ctl_path, display_id) }
    #[cfg(target_os = "macos")]
    { macos_impl::destroy_display(display_ctl_path, display_id) }
}

pub fn extend_desktop() -> Result<()> {
    #[cfg(target_os = "linux")]
    { linux_impl::extend_desktop() }
    #[cfg(target_os = "macos")]
    { macos_impl::extend_desktop() }
}
