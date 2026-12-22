//! Only a token from an existing, active, interactive logon may launch a backend.
//! OwnedHandle closes tokens, process handles and the kill-on-close job on all exits.
use anyhow::{bail, ensure, Context, Result};
use std::{
    collections::BTreeMap,
    ffi::{c_void, OsStr},
    mem::{size_of, size_of_val, zeroed},
    os::windows::{
        ffi::OsStrExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::{LocalFree, WAIT_TIMEOUT},
    Security::{Authorization::ConvertSidToStringSidW, *},
    System::{Environment::*, JobObjects::*, RemoteDesktop::*, Threading::*},
};

fn check(ok: i32) -> Result<()> {
    if ok == 0 {
        return Err(std::io::Error::last_os_error().into());
    }
    Ok(())
}

fn wide(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain([0]).collect()
}

// Windows returns NUL-terminated strings in local allocations and environment blocks.
unsafe fn read_wide(p: *const u16) -> Vec<u16> {
    let mut n = 0;
    while *p.add(n) != 0 {
        n += 1;
    }
    std::slice::from_raw_parts(p, n).to_vec()
}

/// The authentication LUID distinguishes different logons even if Windows reuses a TS id.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct Logon {
    pub session: u32,
    high: i32,
    low: u32,
}

pub struct User {
    sid: String,
    token: OwnedHandle,
    pub logon: Logon,
}

fn identity(token: &OwnedHandle) -> Result<(String, Logon, bool)> {
    // Aligned buffer has space for TOKEN_USER plus the maximum-length SID.
    let mut buffer = [0usize; 128];
    let mut count = 0;
    unsafe {
        let h = token.as_raw_handle();
        check(GetTokenInformation(
            h,
            TokenUser,
            buffer.as_mut_ptr().cast(),
            size_of_val(&buffer) as u32,
            &mut count,
        ))?;
        let sid = (*buffer.as_ptr().cast::<TOKEN_USER>()).User.Sid;
        let mut text = null_mut();
        check(ConvertSidToStringSidW(sid, &mut text))?;
        let sid = String::from_utf16_lossy(&read_wide(text));
        LocalFree(text.cast());

        let mut session = 0u32;
        let mut stats: TOKEN_STATISTICS = zeroed();
        let mut elevation: TOKEN_ELEVATION = zeroed();
        let mut kind: TOKEN_ELEVATION_TYPE = 0;
        for (class, target, bytes) in [
            (
                TokenSessionId,
                (&mut session as *mut u32).cast::<c_void>(),
                size_of_val(&session),
            ),
            (
                TokenStatistics,
                (&mut stats as *mut TOKEN_STATISTICS).cast(),
                size_of_val(&stats),
            ),
            (
                TokenElevation,
                (&mut elevation as *mut TOKEN_ELEVATION).cast(),
                size_of_val(&elevation),
            ),
            (
                TokenElevationType,
                (&mut kind as *mut TOKEN_ELEVATION_TYPE).cast(),
                size_of_val(&kind),
            ),
        ] {
            check(GetTokenInformation(
                h,
                class,
                target,
                bytes as u32,
                &mut count,
            ))?;
        }
        Ok((
            sid,
            Logon {
                session,
                high: stats.AuthenticationId.HighPart,
                low: stats.AuthenticationId.LowPart,
            },
            elevation.TokenIsElevated == 0 && kind == TokenElevationTypeDefault,
        ))
    }
}

fn matches_logon(sid: &str, logon: Logon, actual: &(String, Logon, bool)) -> bool {
    actual.2 && actual.0 == sid && logon.session != 0 && actual.1 == logon
}

pub fn active_user(wanted_sid: &str) -> Result<User> {
    let ids: Vec<u32> = unsafe {
        let mut entries = null_mut();
        let mut count = 0;
        check(WTSEnumerateSessionsW(
            null_mut(),
            0,
            1,
            &mut entries,
            &mut count,
        ))?;
        let mut ids = Vec::new();
        for i in 0..count {
            let item = &*entries.add(i as usize);
            if item.SessionId != 0 && item.State == WTSActive {
                ids.push(item.SessionId);
            }
        }
        WTSFreeMemory(entries.cast());
        ids
    };
    let mut found = None;
    for id in ids {
        let token = unsafe {
            let mut raw = null_mut();
            check(WTSQueryUserToken(id, &mut raw)).context("WTSQueryUserToken")?;
            OwnedHandle::from_raw_handle(raw)
        };
        let (sid, logon, standard) = identity(&token)?;
        if sid == wanted_sid {
            ensure!(
                standard && logon.session == id,
                "expected standard interactive user"
            );
            ensure!(found.is_none(), "ambiguous Windows logon");
            found = Some(User { sid, token, logon });
        }
    }
    found.context("no active logon for mapped SID")
}

fn environment(user: &User, owner: &str, id: &str, key: &str, port: u16) -> Result<Vec<u16>> {
    let mut vars = BTreeMap::new();
    unsafe {
        let mut block = null_mut();
        check(CreateEnvironmentBlock(
            &mut block,
            user.token.as_raw_handle(),
            0,
        ))?;
        let mut p = block.cast::<u16>();
        while *p != 0 {
            let line = read_wide(p);
            p = p.add(line.len() + 1);
            if let Some((name, value)) = String::from_utf16_lossy(&line).split_once('=') {
                // No inherited service credentials, plugin overrides or shared log files.
                let name = name.to_ascii_uppercase();
                if matches!(
                    name.as_str(),
                    "SYSTEMROOT"
                        | "WINDIR"
                        | "SYSTEMDRIVE"
                        | "TEMP"
                        | "TMP"
                        | "USERPROFILE"
                        | "USERNAME"
                        | "USERDOMAIN"
                        | "LOCALAPPDATA"
                        | "APPDATA"
                        | "HOMEDRIVE"
                        | "HOMEPATH"
                        | "COMPUTERNAME"
                        | "PROGRAMDATA"
                        | "PROGRAMFILES"
                        | "PATH"
                ) {
                    vars.insert(name, value.to_owned());
                }
            }
        }
        DestroyEnvironmentBlock(block);
    }
    ensure!(
        vars.get("USERPROFILE").is_some_and(|p| !p.is_empty()),
        "profile unavailable"
    );
    let gst = std::env::var("GSTREAMER_1_0_ROOT_MSVC_X86_64")
        .unwrap_or_else(|_| r"C:\gstreamer\1.0\msvc_x86_64".into());
    let path = vars.remove("PATH").unwrap_or_default();
    vars.insert("PATH".into(), format!(r"{gst}\bin;{path}"));
    vars.insert(
        "GST_PLUGIN_PATH".into(),
        format!(r"{gst}\lib\gstreamer-1.0"),
    );
    for (name, value) in [
        ("OWNER_SUB", owner),
        ("SESSION_ID", id),
        ("BACKEND_TOKEN_SECRET", key),
        ("DISPLAY_INDEX", "0"),
        ("ENABLE_AUDIO", "0"),
        ("PORT", &port.to_string()),
    ] {
        ensure!(!value.contains('\0'), "invalid environment value");
        vars.insert(name.into(), value.into());
    }
    let mut env = Vec::new();
    for (name, value) in vars {
        env.extend(wide(&format!("{name}={value}")));
    }
    env.push(0);
    Ok(env)
}

pub struct Process {
    _job: OwnedHandle,
    process: OwnedHandle,
    pub pid: u32,
    pub logon: Logon,
}

impl Process {
    pub fn alive(&self) -> bool {
        unsafe { WaitForSingleObject(self.process.as_raw_handle(), 0) == WAIT_TIMEOUT }
    }
}

pub fn launch(
    user: &User,
    path: &str,
    owner: &str,
    id: &str,
    key: &str,
    port: u16,
) -> Result<Process> {
    ensure!(
        std::path::Path::new(path).is_absolute(),
        "BACKEND_PATH must be absolute"
    );
    let env = environment(user, owner, id, key, port)?;
    let exe = wide(path);
    let cwd = wide(
        std::path::Path::new(path)
            .parent()
            .and_then(|p| p.to_str())
            .context("backend directory")?,
    );
    let mut desktop = wide(r"winsta0\default");
    unsafe {
        let raw = CreateJobObjectW(null(), null());
        if raw.is_null() {
            return Err(std::io::Error::last_os_error().into());
        }
        let job = OwnedHandle::from_raw_handle(raw);
        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = zeroed();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        check(SetInformationJobObject(
            raw,
            JobObjectExtendedLimitInformation,
            (&limits as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast(),
            size_of_val(&limits) as u32,
        ))?;
        let mut startup: STARTUPINFOW = zeroed();
        startup.cb = size_of::<STARTUPINFOW>() as u32;
        startup.lpDesktop = desktop.as_mut_ptr();
        let mut pi: PROCESS_INFORMATION = zeroed();
        check(CreateProcessAsUserW(
            user.token.as_raw_handle(),
            exe.as_ptr(),
            null_mut(),
            null(),
            null(),
            0,
            CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
            env.as_ptr().cast(),
            cwd.as_ptr(),
            &startup,
            &mut pi,
        ))
        .context("CreateProcessAsUserW")?;
        let process = OwnedHandle::from_raw_handle(pi.hProcess);
        let _thread = OwnedHandle::from_raw_handle(pi.hThread);
        if let Err(e) = check(AssignProcessToJobObject(raw, pi.hProcess)) {
            TerminateProcess(pi.hProcess, 1);
            return Err(e.context("attach backend job"));
        }
        let mut actual = 0;
        check(ProcessIdToSessionId(pi.dwProcessId, &mut actual))?;
        ensure!(
            actual == user.logon.session,
            "backend in unexpected Windows session"
        );
        // Validate the actual suspended child's token, not just its numeric session.
        // On any error the owned job is dropped before any user code can run.
        let mut child_token = null_mut();
        check(OpenProcessToken(pi.hProcess, TOKEN_QUERY, &mut child_token))?;
        let child_token = OwnedHandle::from_raw_handle(child_token);
        let child = identity(&child_token)?;
        ensure!(
            matches_logon(&user.sid, user.logon, &child),
            "unexpected backend identity"
        );
        ensure!(
            active_user(&user.sid)?.logon == user.logon,
            "Windows logon changed during launch"
        );
        if ResumeThread(pi.hThread) == u32::MAX {
            bail!("backend could not resume");
        }
        Ok(Process {
            _job: job,
            process,
            pid: pi.dwProcessId,
            logon: user.logon,
        })
    }
}

impl Process {
    /// Do not accept another user's listener just because the port is open.
    pub fn listening(&self, port: u16) -> bool {
        owns_listener(self.pid, port)
    }
}

fn owns_listener(pid: u32, port: u16) -> bool {
    use windows_sys::Win32::{NetworkManagement::IpHelper::*, Networking::WinSock::AF_INET};
    let mut size = 0;
    unsafe {
        GetExtendedTcpTable(
            null_mut(),
            &mut size,
            0,
            AF_INET as u32,
            TCP_TABLE_OWNER_PID_LISTENER,
            0,
        );
        if size < 4 {
            return false;
        }
        // Allow unrelated sockets to open between the size and data queries.
        size = size.saturating_add(4096);
        let mut table = vec![0u32; (size as usize).div_ceil(4)];
        if GetExtendedTcpTable(
            table.as_mut_ptr().cast(),
            &mut size,
            0,
            AF_INET as u32,
            TCP_TABLE_OWNER_PID_LISTENER,
            0,
        ) != 0
        {
            return false;
        }
        let count = table[0] as usize;
        if count > (table.len() - 1) * 4 / size_of::<MIB_TCPROW_OWNER_PID>() {
            return false;
        }
        let rows =
            std::slice::from_raw_parts(table.as_ptr().add(1).cast::<MIB_TCPROW_OWNER_PID>(), count);
        rows.iter().any(|row| {
            row.dwOwningPid == pid
                && row.dwLocalAddr == 0
                && u16::from_be(row.dwLocalPort as u16) == port
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn a_live_port_is_not_proof_of_backend_ownership() {
        let listener = std::net::TcpListener::bind("0.0.0.0:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        assert!(owns_listener(std::process::id(), port));
        assert!(!owns_listener(u32::MAX, port));
    }

    #[test]
    fn new_logon_does_not_reuse_old_desktop() {
        let old = Logon {
            session: 2,
            high: 0,
            low: 100,
        };
        let accepts =
            |sid: &str, logon, standard| matches_logon("A", old, &(sid.into(), logon, standard));
        assert!(accepts("A", old, true));
        assert!(!accepts("A", Logon { low: 101, ..old }, true));
        assert!(!accepts("A", Logon { session: 3, ..old }, true));
        assert!(!accepts("B", old, true));
        assert!(!accepts("A", old, false));
    }

    #[test]
    fn current_token_identity_can_be_read_without_system_privileges() {
        let mut raw = null_mut();
        let token = unsafe {
            check(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut raw)).unwrap();
            OwnedHandle::from_raw_handle(raw)
        };
        let (sid, logon, _) = identity(&token).unwrap();
        assert!(sid.starts_with("S-1-"));
        let mut id = 0;
        unsafe {
            check(ProcessIdToSessionId(std::process::id(), &mut id)).unwrap();
        }
        assert_eq!(id, logon.session);
    }
}
