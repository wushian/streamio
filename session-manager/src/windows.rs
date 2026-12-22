//! No user creation, impersonation by name, physical-display fallback or persisted PID reuse.
use crate::windows_process::{self, Process};
use anyhow::{ensure, Context, Result};
use axum::{
    extract::{Path, State},
    http::StatusCode,
    routing::get,
    Json, Router,
};
use serde::Deserialize;
use std::{
    collections::{HashMap, HashSet},
    sync::Arc,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use streamio_types::{vdi, SessionInfo, SessionRequest, SessionResponse};
use tokio::sync::Mutex;
use uuid::Uuid;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Mapping {
    sub: String,
    sid: String,
}

fn mappings(json: &str) -> Result<HashMap<String, String>> {
    let mut users = HashMap::new();
    let mut sids = HashSet::new();
    for Mapping { sub, sid } in serde_json::from_str::<Vec<Mapping>>(json)? {
        ensure!(
            !sub.trim().is_empty() && !sub.contains('\0'),
            "invalid OIDC subject"
        );
        let parts: Vec<_> = sid.split('-').collect();
        ensure!(
            sid.starts_with("S-1-5-21-")
                && parts.len() == 8
                && parts[4..]
                    .iter()
                    .all(|p| p.parse::<u32>().is_ok_and(|n| n.to_string() == *p)),
            "expected canonical local or domain account SID"
        );
        ensure!(sids.insert(sid.clone()), "shared Windows SID");
        ensure!(users.insert(sub, sid).is_none(), "duplicate subject");
    }
    ensure!(!users.is_empty(), "no Windows users configured");
    Ok(users)
}

struct Desktop {
    info: SessionInfo,
    process: Process,
}

impl Desktop {
    fn valid(&self) -> bool {
        self.process.alive()
            && self.process.listening(self.info.backend_port)
            && windows_process::active_user(&self.info.os_user)
                .is_ok_and(|user| user.logon == self.process.logon)
    }
    fn response(&self) -> Json<SessionResponse> {
        Json(SessionResponse {
            session_id: self.info.session_id.clone(),
            os_user: self.info.os_user.clone(),
            backend_port: self.info.backend_port,
            display_index: 0,
        })
    }
}

struct Manager {
    users: HashMap<String, String>,
    path: String,
    // Serialize new launches without delaying revocation checks on existing desktops.
    admission: Mutex<()>,
    desktops: Mutex<HashMap<String, Desktop>>,
}

pub fn configured_users() -> Result<HashMap<String, String>> {
    mappings(&std::env::var("WINDOWS_USERS").context("WINDOWS_USERS required")?)
}

pub fn router() -> Result<Router> {
    Ok(routes(configured_users()?))
}

fn routes(users: HashMap<String, String>) -> Router {
    let manager = Arc::new(Manager {
        users,
        path: std::env::var("BACKEND_PATH")
            .unwrap_or_else(|_| crate::default_backend_path().into()),
        admission: Mutex::new(()),
        desktops: Mutex::new(HashMap::new()),
    });
    let monitor = manager.clone();
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_secs(2)).await;
            monitor.desktops.lock().await.retain(|_, d| d.valid());
        }
    });
    Router::new()
        .route("/api/sessions", get(list).post(connect))
        .route("/api/sessions/:id", get(details).delete(disconnect))
        .with_state(manager)
}

async fn connect(
    State(manager): State<Arc<Manager>>,
    Json(req): Json<SessionRequest>,
) -> Result<Json<SessionResponse>, StatusCode> {
    let sid = manager
        .users
        .get(&req.user_id)
        .ok_or(StatusCode::FORBIDDEN)?;
    let _admission = manager.admission.lock().await;
    let mut desktops = manager.desktops.lock().await;
    desktops.retain(|_, d| d.valid());
    let user = windows_process::active_user(sid).map_err(|e| {
        tracing::warn!("No isolated desktop: {e:#}");
        StatusCode::CONFLICT
    })?;
    for d in desktops.values() {
        if d.info.user_id == req.user_id && d.info.os_user == *sid && d.process.logon == user.logon
        {
            return Ok(d.response());
        }
        if d.process.logon.session == user.logon.session || d.info.user_id == req.user_id {
            return Err(StatusCode::CONFLICT);
        }
    }
    let id = Uuid::new_v4().to_string();
    let port = (9001..=9999)
        .find(|p| {
            !desktops.values().any(|d| d.info.backend_port == *p)
                && std::net::TcpListener::bind((std::net::Ipv4Addr::UNSPECIFIED, *p)).is_ok()
        })
        .ok_or(StatusCode::SERVICE_UNAVAILABLE)?;
    drop(desktops);
    let key = vdi::stream_key(&vdi::control::secret(), &id);
    let process = windows_process::launch(&user, &manager.path, &req.user_id, &id, &key, port)
        .map_err(|e| {
            tracing::error!("Backend launch failed: {e:#}");
            StatusCode::SERVICE_UNAVAILABLE
        })?;
    for _ in 0..100 {
        if !process.alive() {
            break;
        }
        if process.listening(port) {
            let info = SessionInfo {
                session_id: id.clone(),
                user_id: req.user_id,
                os_user: sid.clone(),
                display_index: 0,
                display_rect: (0, 0, 0, 0),
                backend_port: port,
                backend_pid: Some(process.pid),
                created_at: SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_secs(),
            };
            let desktop = Desktop { info, process };
            let mut desktops = manager.desktops.lock().await;
            if !desktop.valid() {
                return Err(StatusCode::CONFLICT);
            }
            let response = desktop.response();
            desktops.insert(id, desktop);
            return Ok(response);
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    Err(StatusCode::SERVICE_UNAVAILABLE)
}

async fn list(State(manager): State<Arc<Manager>>) -> Json<Vec<SessionInfo>> {
    let mut desktops = manager.desktops.lock().await;
    desktops.retain(|_, d| d.valid());
    Json(desktops.values().map(|d| d.info.clone()).collect())
}

async fn details(
    State(manager): State<Arc<Manager>>,
    Path(id): Path<String>,
) -> Result<Json<SessionInfo>, StatusCode> {
    let desktops = manager.desktops.lock().await;
    desktops
        .get(&id)
        .filter(|d| d.valid())
        .map(|d| Json(d.info.clone()))
        .ok_or(StatusCode::NOT_FOUND)
}

async fn disconnect(State(manager): State<Arc<Manager>>, Path(id): Path<String>) -> StatusCode {
    // Dropping the job closes all connections. The Windows logon and user apps remain.
    if manager.desktops.lock().await.remove(&id).is_some() {
        StatusCode::NO_CONTENT
    } else {
        StatusCode::NOT_FOUND
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn unique_explicit_mappings_only() {
        let a = r#"{"sub":"a","sid":"S-1-5-21-1-2-3-1001"}"#;
        let b = r#"{"sub":"b","sid":"S-1-5-21-1-2-3-1002"}"#;
        let users = mappings(&format!("[{a},{b}]")).unwrap();
        assert_ne!(users["a"], users["b"]);
        assert!(!users.contains_key("A"));
        assert!(mappings(&format!("[{a},{}]", b.replace("1002", "1001"))).is_err());
        assert!(mappings(&format!("[{a},{}]", b.replace("\"b\"", "\"a\""))).is_err());
        assert!(mappings("[]").is_err());
        assert!(mappings(r#"[{"sub":"a","sid":"S-1-5-18"}]"#).is_err());
    }

    #[tokio::test]
    async fn managed_api_denies_anonymous_and_unmapped_requests() {
        std::env::set_var("VDI_SECRET", Uuid::new_v4().to_string());
        let users = mappings(r#"[{"sub":"a","sid":"S-1-5-21-1-2-3-0"}]"#).unwrap();
        let app = routes(users).layer(axum::middleware::from_fn(vdi::control::authorize));
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let server = tokio::spawn(async move { axum::serve(listener, app).await.unwrap() });
        let client = reqwest::Client::builder().no_proxy().build().unwrap();
        let path = "/api/sessions";
        let req = SessionRequest {
            user_id: "b".into(),
            width: 1920,
            height: 1080,
            refresh_hz: 60,
        };
        let anon = client
            .post(format!("{url}{path}"))
            .json(&req)
            .send()
            .await
            .unwrap();
        assert_eq!(anon.status(), StatusCode::UNAUTHORIZED);
        let signed = vdi::control::request(&client, reqwest::Method::POST, &url, path, Some(&req))
            .send()
            .await
            .unwrap();
        assert_eq!(signed.status(), StatusCode::FORBIDDEN);
        // This syntactically valid SID has no Windows logon on the test machine.
        let missing = SessionRequest {
            user_id: "a".into(),
            ..req
        };
        let result =
            vdi::control::request(&client, reqwest::Method::POST, &url, path, Some(&missing))
                .send()
                .await
                .unwrap();
        assert_eq!(result.status(), StatusCode::CONFLICT);
        let list = vdi::control::request(&client, reqwest::Method::GET, &url, path, None::<&()>)
            .send()
            .await
            .unwrap();
        assert_eq!(list.status(), StatusCode::OK);
        assert!(list.json::<Vec<SessionInfo>>().await.unwrap().is_empty());
        server.abort();
    }
}
