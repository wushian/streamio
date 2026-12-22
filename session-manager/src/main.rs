//! Windows attaches only to independently logged-on users. Unix uses display servers.
#[cfg(unix)]
mod accounts;
#[cfg(unix)]
mod api;
#[cfg(unix)]
mod display;
#[cfg(unix)]
mod input_router;
#[cfg(unix)]
mod launcher;
#[cfg(windows)]
mod windows;
#[cfg(windows)]
mod windows_process;

#[cfg(unix)]
use serde::{Deserialize, Serialize};
#[cfg(unix)]
use std::collections::HashMap;
#[cfg(unix)]
use std::sync::Arc;
use streamio_types::vdi::control;
#[cfg(unix)]
use tokio::sync::RwLock;
#[cfg(unix)]
use tracing::error;
use tracing::{info, warn};

/// Platform-specific state directory for persisting session data.
#[cfg(unix)]
fn state_dir() -> &'static str {
    "/var/lib/streamio"
}

/// Platform-specific log directory.
#[cfg(unix)]
fn log_dir() -> &'static str {
    "/var/log/streamio"
}

/// Default backend executable path.
fn default_backend_path() -> &'static str {
    #[cfg(windows)]
    {
        r"C:\Program Files\Streamio\streamio.exe"
    }
    #[cfg(not(windows))]
    {
        "/usr/local/bin/streamio"
    }
}

/// Default display-ctl executable path.
#[cfg(unix)]
fn default_display_ctl_path() -> &'static str {
    "/usr/local/bin/display-ctl"
}

/// A user's active VDI session.
#[cfg(unix)]
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UserSession {
    pub session_id: String,
    pub user_id: String,
    pub os_user: String,
    pub display_index: u32,
    /// (x, y, width, height) in virtual desktop coordinates
    pub display_rect: (i32, i32, u32, u32),
    pub backend_port: u16,
    #[serde(skip)]
    pub backend_pid: Option<u32>,
    pub created_at: u64, // unix timestamp
}

/// Shared state across all modules.
#[cfg(unix)]
pub struct SessionManagerState {
    pub sessions: RwLock<HashMap<String, UserSession>>,
    pub next_port: RwLock<u16>,
    /// Path to display-ctl executable (Windows only, unused on Linux/macOS)
    pub display_ctl_path: String,
    /// Path to backend executable
    pub backend_path: String,
    /// Service key used to derive each backend key
    pub token_secret: String,
    /// Gateway URL for backend self-registration
    pub gateway_url: String,
}

#[cfg(unix)]
impl SessionManagerState {
    fn new() -> Self {
        Self {
            sessions: RwLock::new(HashMap::new()),
            next_port: RwLock::new(9001),
            display_ctl_path: std::env::var("DISPLAY_CTL_PATH")
                .unwrap_or_else(|_| default_display_ctl_path().to_string()),
            backend_path: std::env::var("BACKEND_PATH")
                .unwrap_or_else(|_| default_backend_path().to_string()),
            token_secret: control::secret(),
            gateway_url: std::env::var("GATEWAY_URL").unwrap_or_default(),
        }
    }

    /// Allocate the next available port for a backend instance.
    pub async fn allocate_port(&self) -> u16 {
        let mut port = self.next_port.write().await;
        let p = *port;
        *port += 1;
        p
    }

    /// Save session state to disk for crash recovery.
    pub async fn persist_state(&self) {
        let sessions = self.sessions.read().await;
        let dir = state_dir();
        let state_file = format!("{}/sessions.json", dir);
        let _ = std::fs::create_dir_all(dir);
        match serde_json::to_string_pretty(&*sessions) {
            Ok(json) => {
                if let Err(e) = std::fs::write(&state_file, &json) {
                    error!("Failed to persist session state: {}", e);
                }
            }
            Err(e) => error!("Failed to serialize sessions: {}", e),
        }
    }

    /// Restore session state from disk. Does not restart backends — just loads metadata.
    pub async fn restore_state(&self) {
        let state_file = format!("{}/sessions.json", state_dir());
        match std::fs::read_to_string(&state_file) {
            Ok(json) => match serde_json::from_str::<HashMap<String, UserSession>>(&json) {
                Ok(restored) => {
                    info!("Restored {} sessions from disk", restored.len());
                    let mut sessions = self.sessions.write().await;
                    *sessions = restored;
                }
                Err(e) => warn!("Failed to parse session state: {}", e),
            },
            Err(_) => info!("No previous session state found"),
        }
    }
}

/// Core async entrypoint shared across all platforms.
async fn run() {
    let _ = control::secret();
    let gateway_url = std::env::var("GATEWAY_URL").unwrap_or_default();
    #[cfg(windows)]
    let app = windows::router().expect("invalid Windows isolation configuration");
    #[cfg(unix)]
    let app = {
        let state = Arc::new(SessionManagerState::new());

        // Restore previous session metadata (won't restart backends)
        state.restore_state().await;

        // Start input router
        let input_state = input_router::start(state.clone()).await;

        api::router(state, input_state)
    };

    // Start REST API server
    let api_port: u16 = std::env::var("SESSION_MANAGER_PORT")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(9100);

    info!("Session manager starting on port {}", api_port);

    let app = app.layer(axum::middleware::from_fn(control::authorize));
    let addr = std::net::SocketAddr::from(([0, 0, 0, 0], api_port));
    let listener = tokio::net::TcpListener::bind(addr)
        .await
        .expect("Failed to bind API port");
    info!("Session manager API listening on http://{}", addr);

    // Self-register with gateway (if GATEWAY_URL is set)
    if !gateway_url.is_empty() {
        let gw_url = gateway_url;
        let port = api_port;
        tokio::spawn(async move {
            register_with_gateway(&gw_url, port).await;
        });
    }

    axum::serve(listener, app).await.expect("API server failed");
}

/// Register this session manager with the gateway as a host.
/// Retries every 10s until successful, then heartbeats every 30s.
async fn register_with_gateway(gateway_url: &str, port: u16) {
    let host_id = std::env::var("HOST_ID")
        .ok()
        .and_then(|s| uuid::Uuid::parse_str(&s).ok())
        .unwrap_or_else(uuid::Uuid::new_v4);

    let label = std::env::var("HOST_LABEL").ok();
    let max_sessions: u32 = std::env::var("MAX_SESSIONS")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(5);

    let platform = if cfg!(windows) {
        "windows"
    } else if cfg!(target_os = "linux") {
        "linux"
    } else {
        "macos"
    };

    // Determine our own URL that the gateway can reach
    let self_url = std::env::var("SESSION_MANAGER_URL").unwrap_or_else(|_| {
        // Try to guess from hostname
        let hostname = hostname::get()
            .ok()
            .and_then(|h| h.into_string().ok())
            .unwrap_or_else(|| "localhost".to_string());
        format!("http://{}:{}", hostname, port)
    });

    let heartbeat_path = format!("/internal/hosts/{}/heartbeat", host_id);

    let body = serde_json::json!({
        "id": host_id,
        "url": self_url,
        "label": label,
        "platform": platform,
        "max_sessions": max_sessions,
    });

    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(5))
        .build()
        .unwrap_or_default();

    // Registration loop — retry until successful
    loop {
        match control::request(
            &client,
            reqwest::Method::POST,
            gateway_url,
            "/internal/hosts/register",
            Some(&body),
        )
        .send()
        .await
        {
            Ok(resp) if resp.status().is_success() => {
                info!("Registered with gateway as host {} ({})", host_id, self_url);
                break;
            }
            Ok(resp) => {
                warn!(
                    "Gateway registration returned {}, retrying in 10s",
                    resp.status()
                );
            }
            Err(e) => {
                warn!(
                    "Failed to reach gateway at {}: {}, retrying in 10s",
                    gateway_url, e
                );
            }
        }
        tokio::time::sleep(std::time::Duration::from_secs(10)).await;
    }

    // Heartbeat loop — every 30s
    loop {
        tokio::time::sleep(std::time::Duration::from_secs(30)).await;
        if let Err(e) = control::request(
            &client,
            reqwest::Method::POST,
            gateway_url,
            &heartbeat_path,
            None::<&()>,
        )
        .send()
        .await
        {
            warn!("Gateway heartbeat failed: {}", e);
        }
    }
}

fn main() {
    if std::env::args_os().nth(1).as_deref() == Some(std::ffi::OsStr::new("--version")) {
        println!("streamio-session-manager {}", streamio_types::VERSION);
        return;
    }
    // Validate the mapping before taking the instance mutex or binding any port.
    #[cfg(windows)]
    match streamio_types::service_config::load(streamio_types::service_config::Service::Manager) {
        Ok(true) => {
            if let Err(e) = windows::configured_users() {
                eprintln!("Invalid Windows configuration: {e}");
                std::process::exit(1);
            }
            println!("Session manager configuration OK");
            return;
        }
        Err(e) => {
            eprintln!("Invalid service configuration: {e}");
            std::process::exit(1);
        }
        Ok(false) => {}
    }
    // ── Windows: service entry with mutex guard and file logging ──
    #[cfg(windows)]
    {
        // Single-instance guard via Windows named mutex
        #[link(name = "kernel32")]
        extern "system" {
            fn CreateMutexA(
                sa: *mut std::ffi::c_void,
                own: i32,
                name: *const u8,
            ) -> *mut std::ffi::c_void;
            fn GetLastError() -> u32;
        }
        let mutex_name = b"Global\\StreamioSessionManager\0";
        let handle = unsafe { CreateMutexA(std::ptr::null_mut(), 1, mutex_name.as_ptr()) };
        if handle.is_null() || unsafe { GetLastError() } == 183 {
            eprintln!("Another instance is already running, exiting.");
            std::process::exit(0);
        }

        tracing_subscriber::fmt()
            .with_env_filter(
                tracing_subscriber::EnvFilter::try_from_default_env()
                    .unwrap_or_else(|_| "info".into()),
            )
            .init();
        let rt = tokio::runtime::Runtime::new().expect("Failed to create tokio runtime");
        rt.block_on(run());
    }

    // ── Linux / macOS: stderr logging, file lock, simple runtime ──
    #[cfg(not(windows))]
    {
        use tracing_subscriber::EnvFilter;

        // Ensure state and log directories exist
        let _ = std::fs::create_dir_all(state_dir());
        let _ = std::fs::create_dir_all(log_dir());

        // Single-instance guard via file lock
        let lock_path = format!("{}/session-manager.lock", state_dir());
        let lock_file = std::fs::OpenOptions::new()
            .create(true)
            .write(true)
            .truncate(true)
            .open(&lock_path);

        if let Ok(ref file) = lock_file {
            use std::os::unix::io::AsRawFd;
            let fd = file.as_raw_fd();
            // Try non-blocking exclusive lock
            let ret = unsafe { libc::flock(fd, libc::LOCK_EX | libc::LOCK_NB) };
            if ret != 0 {
                eprintln!("Another instance is already running, exiting.");
                std::process::exit(0);
            }
            // Write our PID
            use std::io::Write;
            let _ = (&*file).write_all(format!("{}", std::process::id()).as_bytes());
        }

        // Log to stderr (or file if STREAMIO_LOG_FILE is set)
        if let Ok(log_path) = std::env::var("STREAMIO_LOG_FILE") {
            let log_file = std::fs::OpenOptions::new()
                .create(true)
                .append(true)
                .open(&log_path)
                .expect("Failed to open log file");
            tracing_subscriber::fmt()
                .with_env_filter(
                    EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info")),
                )
                .with_writer(std::sync::Mutex::new(log_file))
                .with_ansi(false)
                .init();
        } else {
            tracing_subscriber::fmt()
                .with_env_filter(
                    EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info")),
                )
                .init();
        }

        let rt = tokio::runtime::Runtime::new().expect("Failed to create tokio runtime");
        rt.block_on(run());
    }
}
