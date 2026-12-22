use anyhow::{anyhow, Result};
use chrono::Utc;
use jsonwebtoken::{decode, encode, DecodingKey, EncodingKey, Header, Validation};
use redis::{aio::MultiplexedConnection, AsyncCommands};
use streamio_types::{Role, SessionClaims};
use uuid::Uuid;

const SESSION_DURATION_SECS: i64 = 8 * 3600; // 8 hours
pub const COOKIE_NAME: &str = "sid";

pub struct SessionManager {
    encoding_key: EncodingKey,
    decoding_key: DecodingKey,
}

impl SessionManager {
    pub fn new(secret: String) -> Self {
        SessionManager {
            encoding_key: EncodingKey::from_secret(secret.as_bytes()),
            decoding_key: DecodingKey::from_secret(secret.as_bytes()),
        }
    }

    /// Issue a signed JWT for a user.
    pub fn issue(
        &self,
        sub: String,
        email: String,
        role: Role,
        backend_id: Option<Uuid>,
    ) -> Result<String> {
        let claims = SessionClaims {
            jti: Uuid::new_v4(),
            sub,
            email,
            role,
            backend_id,
            exp: Utc::now().timestamp() + SESSION_DURATION_SECS,
        };
        encode(&Header::default(), &claims, &self.encoding_key)
            .map_err(|e| anyhow!("JWT encode error: {e}"))
    }

    /// Verify and decode a JWT. Returns the claims or an error.
    pub fn verify(&self, token: &str) -> Result<SessionClaims> {
        let mut validation = Validation::default();
        validation.validate_exp = true;
        validation.leeway = 0;
        decode::<SessionClaims>(token, &self.decoding_key, &validation)
            .map(|d| d.claims)
            .map_err(|e| anyhow!("JWT verify error: {e}"))
    }
}

// Only browser cookies issued by the OIDC callback are registered here.
// A backend token must never authenticate a browser or extend a login.
fn login_key(claims: &SessionClaims) -> String {
    format!("streamio:login:{}", claims.jti)
}

pub async fn register(
    mut redis: MultiplexedConnection,
    claims: &SessionClaims,
) -> redis::RedisResult<()> {
    redis
        .set_ex(login_key(claims), &claims.sub, SESSION_DURATION_SECS as u64)
        .await
}

pub async fn revoke(
    mut redis: MultiplexedConnection,
    claims: &SessionClaims,
) -> redis::RedisResult<()> {
    redis.del(login_key(claims)).await
}

pub async fn active(mut redis: MultiplexedConnection, claims: &SessionClaims) -> bool {
    let owner = tokio::time::timeout(
        std::time::Duration::from_secs(2),
        redis.get::<_, Option<String>>(login_key(claims)),
    )
    .await;
    matches!(owner, Ok(Ok(Some(sub))) if sub == claims.sub && Utc::now().timestamp() < claims.exp)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn simultaneous_logins_have_independent_revocation_keys() {
        let sessions = SessionManager::new("only-for-unit-tests".into());
        let issue = || {
            sessions
                .issue("alice".into(), String::new(), Role::User, None)
                .unwrap()
        };
        let first = sessions.verify(&issue()).unwrap();
        let second = sessions.verify(&issue()).unwrap();
        assert_ne!(login_key(&first), login_key(&second));
        assert!(sessions
            .verify(&streamio_types::vdi::ticket("only-for-unit-tests", "alice", "a").unwrap())
            .is_err());
    }
}
