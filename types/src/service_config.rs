//! Windows services receive only the path to a private configuration file.
//! Read it before starting any worker threads. Never evaluate it as a script.
use std::{collections::HashMap, env, io, path::PathBuf};

#[derive(Clone, Copy)]
pub enum Service {
    Gateway,
    Manager,
}

fn invalid(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidInput, message.into())
}

fn parse(service: Service, text: &str) -> io::Result<HashMap<&str, &str>> {
    let required: &[&str] = match service {
        Service::Gateway => &[
            "VDI_SECRET",
            "JWT_SECRET",
            "DATABASE_URL",
            "REDIS_URL",
            "GATEWAY_ORIGIN",
            "OIDC_ISSUER_URL",
            "OIDC_CLIENT_ID",
            "OIDC_CLIENT_SECRET",
            "OIDC_REDIRECT_URI",
        ],
        Service::Manager => &[
            "VDI_SECRET",
            "WINDOWS_USERS",
            "HOST_ID",
            "GATEWAY_URL",
            "SESSION_MANAGER_URL",
        ],
    };
    let optional: &[&str] = match service {
        Service::Gateway => &["ADMIN_SUBS"],
        Service::Manager => &["HOST_LABEL", "MAX_SESSIONS"],
    };
    let mut values = HashMap::new();
    for (index, line) in text.trim_start_matches('\u{feff}').lines().enumerate() {
        if line.trim().is_empty() || line.trim_start().starts_with('#') {
            continue;
        }
        let error = || {
            invalid(format!(
                "Invalid or duplicate service setting on line {}",
                index + 1
            ))
        };
        let (key, value) = line.split_once('=').ok_or_else(error)?;
        if (!required.contains(&key) && !optional.contains(&key))
            || value.contains(['\0', '\r'])
            || values.insert(key, value).is_some()
        {
            return Err(error());
        }
    }
    for &key in required {
        if values.get(key).is_none_or(|v| v.trim().is_empty()) {
            return Err(invalid(format!("Missing {key} in service configuration")));
        }
    }
    if values["VDI_SECRET"].trim().len() < 32 {
        return Err(invalid("VDI_SECRET must contain at least 32 bytes"));
    }
    match service {
        Service::Gateway => {
            if values["JWT_SECRET"].trim().len() < 32
                || values["JWT_SECRET"] == values["VDI_SECRET"]
            {
                return Err(invalid(
                    "JWT_SECRET must be at least 32 bytes and different from VDI_SECRET",
                ));
            }
            for (key, schemes) in [
                ("DATABASE_URL", ["postgres", "postgresql"]),
                ("REDIS_URL", ["redis", "rediss"]),
            ] {
                if !reqwest::Url::parse(values[key])
                    .is_ok_and(|url| schemes.contains(&url.scheme()))
                {
                    return Err(invalid(format!("Invalid {key}")));
                }
            }
            values.entry("ADMIN_SUBS").or_insert("");
            values.insert("STREAMIO_LEGACY_POOL", "0");
        }
        Service::Manager => {
            uuid::Uuid::parse_str(values["HOST_ID"]).map_err(|_| invalid("Invalid HOST_ID"))?;
            if values
                .get("MAX_SESSIONS")
                .is_some_and(|v| !v.parse::<u32>().is_ok_and(|n| n > 0))
            {
                return Err(invalid("Invalid MAX_SESSIONS"));
            }
        }
    }
    for key in [
        "GATEWAY_ORIGIN",
        "OIDC_ISSUER_URL",
        "OIDC_REDIRECT_URI",
        "GATEWAY_URL",
        "SESSION_MANAGER_URL",
    ] {
        if let Some(value) = values.get(key) {
            let valid = reqwest::Url::parse(value).is_ok_and(|u| {
                matches!(u.scheme(), "http" | "https")
                    && u.has_host()
                    && u.username().is_empty()
                    && u.password().is_none()
            });
            if !valid {
                return Err(invalid(format!("Invalid {key}")));
            }
        }
    }
    Ok(values)
}

/// Returns true for a validation-only invocation. Direct launches without a file
/// keep the environment-based configuration supported by earlier releases.
pub fn load(service: Service) -> io::Result<bool> {
    let check = env::args_os().nth(1).as_deref() == Some(std::ffi::OsStr::new("--check-config"));
    let Some(file) = env::var_os("STREAMIO_CONFIG_FILE") else {
        return if check {
            Err(invalid("STREAMIO_CONFIG_FILE required"))
        } else {
            Ok(false)
        };
    };
    let path = PathBuf::from(file);
    if !path.is_absolute() {
        return Err(invalid("STREAMIO_CONFIG_FILE must be absolute"));
    }
    let content = std::fs::read_to_string(path)?;
    for (name, value) in parse(service, &content)? {
        env::set_var(name, value);
    }
    Ok(check)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gateway_configuration_cannot_inherit_admins_or_enable_shared_pool() {
        let vdi = uuid::Uuid::new_v4().to_string();
        let jwt = uuid::Uuid::new_v4().to_string();
        let data = format!(
            "VDI_SECRET={vdi}\nJWT_SECRET={jwt}\nDATABASE_URL=postgres://localhost/db\n\
             REDIS_URL=redis://localhost/\nGATEWAY_ORIGIN=https://gw.example\n\
             OIDC_ISSUER_URL=https://issuer.example\nOIDC_CLIENT_ID=test\n\
             OIDC_CLIENT_SECRET=value!=%\nOIDC_REDIRECT_URI=https://gw.example/auth/callback\n"
        );
        let settings = parse(Service::Gateway, &data).unwrap();
        assert_eq!(settings["ADMIN_SUBS"], "");
        assert_eq!(settings["STREAMIO_LEGACY_POOL"], "0");
        assert!(parse(Service::Gateway, &data.replace(&jwt, &vdi)).is_err());
        assert!(parse(Service::Gateway, &data.replace("redis://", "https://")).is_err());
        assert!(parse(Service::Gateway, &format!("{data}STREAMIO_LEGACY_POOL=1")).is_err());
    }

    #[test]
    fn configuration_is_literal_and_role_scoped() {
        let data = format!(
            "\u{feff}# private\r\nVDI_SECRET={}\r\nHOST_ID={}\nGATEWAY_URL=https://gw.local\nSESSION_MANAGER_URL=https://mgr.local\nWINDOWS_USERS=[{{\"sub\":\"!%&=a\"}}]\n",
            uuid::Uuid::new_v4(), uuid::Uuid::new_v4()
        );
        let parsed = parse(Service::Manager, &data).unwrap();
        assert_eq!(parsed["WINDOWS_USERS"], r#"[{"sub":"!%&=a"}]"#);
        for line in [
            "VDI_SECRET=private",
            "JWT_SECRET=private",
            "BACKEND_PATH=private",
            "PATH=private",
            "bad private",
        ] {
            let err = parse(Service::Manager, &format!("{data}{line}")).unwrap_err();
            assert!(!err.to_string().contains("private"));
        }
        assert!(parse(Service::Gateway, &data).is_err());
    }
}
