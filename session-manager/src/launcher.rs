//! Backend process launcher.
//!
//! Launches one backend instance per user session under the user's
//! local OS account, targeting a specific virtual display.
//!
//! - **Linux**: `sudo -u {user}` with DISPLAY=:{N}
//! - **macOS**: `sudo -u {user}` with env vars

use anyhow::{anyhow, Result};
use tracing::info;

/// Handle to a launched backend process.
pub struct BackendProcess {
    child: Option<std::process::Child>,
    pub pid: u32,
}

#[cfg(target_os = "linux")]
mod linux_impl {
    use super::*;

    pub fn launch_backend(
        backend_path: &str,
        username: &str,
        _password: &str,
        port: u16,
        display_index: u32,
        session_id: &str,
        owner: &str,
        token_secret: &str,
        gateway_url: &str,
    ) -> Result<BackendProcess> {
        let log_file = format!("/var/log/streamio/backend-{}.log", session_id);

        info!(
            "Launching backend: user={}, port={}, DISPLAY=:{}, session={}",
            username, port, display_index, session_id
        );

        // Allow the user to connect to the Xvfb display
        let _ = std::process::Command::new("xhost")
            .env("DISPLAY", format!(":{}", display_index))
            .arg(format!("+SI:localuser:{}", username))
            .output();

        let child = std::process::Command::new("sudo")
            .args(["-u", username, "--preserve-env=DISPLAY,PORT,SESSION_ID,OWNER_SUB,BACKEND_TOKEN_SECRET,GATEWAY_URL,RUST_LOG,STREAMIO_LOG_FILE,GST_PLUGIN_PATH,GST_PLUGIN_SYSTEM_PATH"])
            .env("DISPLAY", format!(":{}", display_index))
            .env("PORT", port.to_string())
            .env("SESSION_ID", session_id)
            .env("OWNER_SUB", owner)
            .env_remove("VDI_SECRET")
            .env("BACKEND_TOKEN_SECRET", token_secret)
            .env("GATEWAY_URL", gateway_url)
            .env("RUST_LOG", "info")
            .env("STREAMIO_LOG_FILE", &log_file)
            .arg(backend_path)
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map_err(|e| anyhow!("Failed to launch backend: {}", e))?;

        let pid = child.id();
        info!(
            "Backend launched: pid={}, port={}, display=:{}, user={}",
            pid, port, display_index, username
        );

        Ok(BackendProcess {
            child: Some(child),
            pid,
        })
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
// macOS — sudo -u {user}
// ═══════════════════════════════════════════════════════════════════════════════

#[cfg(target_os = "macos")]
mod macos_impl {
    use super::*;

    pub fn launch_backend(
        backend_path: &str,
        username: &str,
        _password: &str,
        port: u16,
        display_index: u32,
        session_id: &str,
        owner: &str,
        token_secret: &str,
        gateway_url: &str,
    ) -> Result<BackendProcess> {
        let log_file = format!("/var/log/streamio/backend-{}.log", session_id);

        info!(
            "Launching backend: user={}, port={}, display={}, session={}",
            username, port, display_index, session_id
        );

        let child = std::process::Command::new("sudo")
            .args(["-u", username])
            .env("PORT", port.to_string())
            .env("DISPLAY_INDEX", display_index.to_string())
            .env("SESSION_ID", session_id)
            .env("OWNER_SUB", owner)
            .env_remove("VDI_SECRET")
            .env("BACKEND_TOKEN_SECRET", token_secret)
            .env("GATEWAY_URL", gateway_url)
            .env("RUST_LOG", "info")
            .env("STREAMIO_LOG_FILE", &log_file)
            .arg(backend_path)
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map_err(|e| anyhow!("Failed to launch backend: {}", e))?;

        let pid = child.id();
        info!(
            "Backend launched: pid={}, port={}, display={}, user={}",
            pid, port, display_index, username
        );

        Ok(BackendProcess {
            child: Some(child),
            pid,
        })
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
// Public API
// ═══════════════════════════════════════════════════════════════════════════════

pub fn launch_backend(
    backend_path: &str,
    username: &str,
    password: &str,
    port: u16,
    display_index: u32,
    session_id: &str,
    owner: &str,
    token_secret: &str,
    gateway_url: &str,
) -> Result<BackendProcess> {
    #[cfg(target_os = "linux")]
    {
        linux_impl::launch_backend(
            backend_path,
            username,
            password,
            port,
            display_index,
            session_id,
            owner,
            token_secret,
            gateway_url,
        )
    }
    #[cfg(target_os = "macos")]
    {
        macos_impl::launch_backend(
            backend_path,
            username,
            password,
            port,
            display_index,
            session_id,
            owner,
            token_secret,
            gateway_url,
        )
    }
}
