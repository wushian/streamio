//! Managed streams use a different key and claims from browser cookies.
use hmac::{Hmac, Mac};
use jsonwebtoken::{decode, encode, DecodingKey, EncodingKey, Header, Validation};
use serde::{Deserialize, Serialize};
use sha2::Sha256;

fn now() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

fn validation() -> Validation {
    let mut validation = Validation::default();
    validation.leeway = 0;
    validation
}

/// Only this derived key may enter a user's environment.
pub fn stream_key(master: &str, id: &str) -> String {
    let mut mac = Hmac::<Sha256>::new_from_slice(master.as_bytes()).expect("HMAC key");
    mac.update(b"streamio/stream/v1\0");
    mac.update(id.as_bytes());
    format!("{:x}", mac.finalize().into_bytes())
}

/// The gateway checks this response before it forwards any browser frames. A stale
/// port or an old, unauthenticated backend cannot establish a managed stream.
pub const PROOF_HEADER: &str = "x-streamio-proof";

pub fn backend_proof(key: &str, ticket: &str) -> String {
    let mut mac = Hmac::<Sha256>::new_from_slice(key.as_bytes()).expect("HMAC key");
    mac.update(b"streamio/backend/v1\0");
    mac.update(ticket.as_bytes());
    format!("{:x}", mac.finalize().into_bytes())
}

#[derive(Serialize, Deserialize)]
struct Ticket {
    sub: String,
    session_id: String,
    exp: u64,
}

pub fn ticket(master: &str, sub: &str, id: &str) -> jsonwebtoken::errors::Result<String> {
    encode(
        &Header::default(),
        &Ticket {
            sub: sub.into(),
            session_id: id.into(),
            exp: now() + 30,
        },
        &EncodingKey::from_secret(stream_key(master, id).as_bytes()),
    )
}

pub fn accepts(key: &str, sub: &str, id: &str, token: &str) -> bool {
    !key.is_empty()
        && !sub.is_empty()
        && !id.is_empty()
        && decode::<Ticket>(
            token,
            &DecodingKey::from_secret(key.as_bytes()),
            &validation(),
        )
        .is_ok_and(|t| t.claims.sub == sub && t.claims.session_id == id)
}

#[cfg(feature = "control")]
pub mod control {
    use super::*;
    use axum::{
        body::{to_bytes, Body},
        extract::Request,
        http::StatusCode,
        middleware::Next,
        response::Response,
    };
    use sha2::Digest;

    pub fn secret() -> String {
        let secret = std::env::var("VDI_SECRET").unwrap_or_default();
        assert!(
            secret.trim().len() >= 32,
            "VDI_SECRET must contain at least 32 bytes"
        );
        secret
    }

    #[derive(Serialize, Deserialize)]
    struct Permit {
        method: String,
        path: String,
        digest: String,
        exp: u64,
    }

    fn sign(key: &str, method: &str, path: &str, body: &[u8]) -> String {
        encode(
            &Header::default(),
            &Permit {
                method: method.into(),
                path: path.into(),
                digest: format!("{:x}", Sha256::digest(body)),
                exp: now() + 30,
            },
            &EncodingKey::from_secret(key.as_bytes()),
        )
        .expect("serialize control permit")
    }

    pub fn request(
        client: &reqwest::Client,
        method: reqwest::Method,
        base: &str,
        path: &str,
        body: Option<&impl Serialize>,
    ) -> reqwest::RequestBuilder {
        let data = body
            .map(|b| serde_json::to_vec(b).expect("serialize control request"))
            .unwrap_or_default();
        let token = sign(&secret(), method.as_str(), path, &data);
        client
            .request(method, format!("{}{path}", base.trim_end_matches('/')))
            .bearer_auth(token)
            .header("content-type", "application/json")
            .body(data)
    }

    fn valid(key: &str, method: &str, path: &str, body: &[u8], token: &str) -> bool {
        decode::<Permit>(
            token,
            &DecodingKey::from_secret(key.as_bytes()),
            &validation(),
        )
        .is_ok_and(|p| {
            p.claims.method == method
                && p.claims.path == path
                && p.claims.digest == format!("{:x}", Sha256::digest(body))
        })
    }

    pub async fn authorize(req: Request, next: Next) -> Result<Response, StatusCode> {
        let (parts, body) = req.into_parts();
        let token = parts
            .headers
            .get("authorization")
            .and_then(|h| h.to_str().ok())
            .and_then(|s| s.strip_prefix("Bearer "))
            .ok_or(StatusCode::UNAUTHORIZED)?;
        let bytes = to_bytes(body, 65536)
            .await
            .map_err(|_| StatusCode::BAD_REQUEST)?;
        if !valid(
            &secret(),
            parts.method.as_str(),
            parts.uri.path(),
            &bytes,
            token,
        ) {
            return Err(StatusCode::UNAUTHORIZED);
        }
        Ok(next
            .run(Request::from_parts(parts, Body::from(bytes)))
            .await)
    }

    #[test]
    fn permits_are_bound_to_request_and_service_key() {
        let token = sign("master", "POST", "/api/sessions", b"alice");
        assert!(valid("master", "POST", "/api/sessions", b"alice", &token));
        assert!(!valid("master", "POST", "/api/sessions", b"bob", &token));
        assert!(!valid(
            "master",
            "DELETE",
            "/api/sessions",
            b"alice",
            &token
        ));
        assert!(!valid("master", "POST", "/other", b"alice", &token));
        assert!(!valid(
            &stream_key("master", "a"),
            "POST",
            "/api/sessions",
            b"alice",
            &token
        ));
        assert!(!valid("master", "POST", "/api/sessions", b"alice", ""));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expired_tickets_and_mismatched_proofs_fail() {
        let key = stream_key("master", "a");
        let token = encode(
            &Header::default(),
            &Ticket {
                sub: "alice".into(),
                session_id: "a".into(),
                exp: now() - 1,
            },
            &EncodingKey::from_secret(key.as_bytes()),
        )
        .unwrap();
        assert!(!accepts(&key, "alice", "a", &token));
        assert_ne!(
            backend_proof(&key, &token),
            backend_proof(&key, "different")
        );
        assert_ne!(
            backend_proof(&key, &token),
            backend_proof(&stream_key("master", "b"), &token)
        );
    }

    #[test]
    fn stream_tickets_cannot_cross_users_or_sessions() {
        let a = stream_key("master", "a");
        let b = stream_key("master", "b");
        let token = ticket("master", "alice", "a").unwrap();
        assert!(accepts(&a, "alice", "a", &token));
        assert!(!accepts(&a, "bob", "a", &token));
        assert!(!accepts(&a, "alice", "b", &token));
        assert!(!accepts(&b, "alice", "a", &token));
        assert!(!accepts(&a, "alice", "a", ""));
        assert!(!accepts("", "alice", "a", &token));
    }
}
