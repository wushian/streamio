# Streamio

Streamio streams an interactive desktop to a browser using WebRTC and GStreamer. The Windows session manager attaches to an **existing Windows logon** for the authenticated user. Each managed desktop runs under a separate standard Windows account and in a separate interactive session.

## Windows isolation

```text
Browser → OIDC gateway → signed request → LocalSystem session manager
                                         ├─ SID A, logon A → backend A
                                         └─ SID B, logon B → backend B
```

- The gateway checks the host assignment, session owner and current manager state. A managed backend accepts only short-lived tickets for its owner and session. The browser connects through the gateway.
- The manager matches the configured SID against active WTS user tokens. Missing, ambiguous, elevated or mismatched logons are rejected. A reconnect must match the Windows session ID and authentication LUID. Stored PIDs and old display assignments cannot establish identity.
- The backend runs on the user's default desktop with the user's profile and environment. It captures monitor 0 and injects input locally. Managed Windows audio is disabled to avoid sharing host audio. The user cannot select another display in the URL.
- Disconnect stops the managed Windows backend. User applications remain in the Windows logon. Loss of the logon or manager also stops the backend. Opening the desktop again goes through the manager.
- The host must supply the logons. Streamio does not turn one interactive desktop into multiple independent desktops or create RDS sessions. Use a dedicated host or VM per user when the OS cannot provide simultaneous active logons. Follow the Windows deployment and licensing requirements for your environment.
- Windows account permissions still govern access to shared folders, devices and network resources. Use separate VMs for users requiring separate kernels or isolation from host administrators.

## Release packages

The GitHub Actions **Release** workflow builds and tests the Windows desktop, gateway and session manager together. Each Windows ZIP has four executables at the root (backend, gateway, session manager and `streamio-setup.exe`), the GStreamer runtime and plugins, licenses and this guide. Use an administrator-owned installation directory. The ZIP excludes local settings and credentials. Configure the service environments separately and keep them outside the extracted folder. The Windows bundle includes the runtime, so a separate GStreamer installation is only needed for source builds.

Linux x86-64 and macOS arm64 tarballs contain the standalone streaming backend. Configure Apple Developer ID credentials in the `dev` environment for distribution signing. Without them, the macOS build uses an ad hoc signature. Manual builds always use the ad hoc signature.

- Run **Actions → Release → Run workflow** with an optional version such as `1.2.3-rc.1` to test all three packages as workflow artifacts. This never creates a release, even for a tag.
- Pushing a tag such as `v1.2.3` publishes only after all builds and checks pass. A suffix such as `-rc.1` marks a prerelease. Download the archive for your platform and verify its SHA-256 against `SHA256SUMS`. Run each executable with `--version` to check the build before deployment.

## Quick start

### Windows managed desktops

1. Provision a separate **standard** Windows account per user. Obtain the exact OIDC subject from the gateway and the account SID using `whoami /user` inside that user's logon. Use one trusted OIDC issuer per deployment. Restrict access to the manager configuration and binaries to administrators.
2. Set independent high-entropy secrets of at least 32 bytes. Set `JWT_SECRET` only on the gateway. Set `VDI_SECRET` on the gateway and trusted managers only, in service-specific environments. Never use machine-wide environment variables for secrets. Keep clocks synchronized.
3. Configure the manager's `WINDOWS_USERS` with a JSON array like the example below. Replace both example identifiers. A single entry is sufficient for a dedicated VM.

```json
[
  {"sub":"oidc-subject-A","sid":"S-1-5-21-111-222-333-1001"},
  {"sub":"oidc-subject-B","sid":"S-1-5-21-111-222-333-1002"}
]
```

4. Extract the Windows package, or install a source build and GStreamer in administrator-controlled paths. Run `streamio-session-manager.exe` as LocalSystem with the privileges required by [WTSQueryUserToken](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsqueryusertoken) and [CreateProcessAsUserW](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessasuserw), using a service wrapper. The manager never takes a Windows password. Neither the legacy input helper nor the virtual display drivers are required.
5. Set a stable UUID in `HOST_ID`, the gateway base URL in `GATEWAY_URL` and the manager base URL in `SESSION_MANAGER_URL` for registration. Restrict manager port 9100 and backend ports 9001–9999 to the gateway. Use an encrypted private network or TLS termination for all internal HTTP and WebSocket hops. Signed requests do not encrypt traffic. With HTTPS manager URLs, provide WSS termination on the backend ports as well.
6. Sign in to Windows and keep the assigned desktop active and unlocked. In the gateway admin panel assign the user to the host. Connect through `/portal`. HTTP 403 indicates an unassigned or unmapped identity. HTTP 409 indicates no unique eligible active desktop or a session conflict.

### Windows services and foreground diagnostics

Use the Windows ZIP containing `nssm.exe` and the deployment scripts (added after v0.1.0). Verify its checksum, then extract the entire archive to a dedicated administrator-owned directory such as `%ProgramFiles%\Streamio`. Standard users need read and execute access to the runtime. Only administrators and SYSTEM should be able to change the installation. Keep the NSSM executable, scripts, executables, DLLs and `lib` together. `streamio-setup.exe` includes the .NET runtime, but its setup window needs the `*_cor3.dll` files beside it. The included NSSM 2.24 win64 works offline. `get-nssm.cmd` verifies the existing binary or downloads the pinned official archive if the binary is absent.

#### Setup entry points

Two entry points check, install and start the services. Both use `streamio-setup.exe` and read and write the same `service-config.cmd` and `%ProgramData%\Streamio\<role>\service.env`, so you can switch between them at any time.

- `streamio-ui.cmd` opens a setup window. It asks for elevation and needs a Windows desktop. Use the command line on Server Core. `streamio-ui-legacy.cmd` opens the earlier PowerShell version of the same window as a fallback.
- `start-streamio.cmd` does the same work on the command line. It asks for elevation when started interactively.

```bat
start-streamio.cmd
start-streamio.cmd gateway
start-streamio.cmd check
start-streamio.cmd check json
```

Without a role, `start-streamio.cmd` handles the roles in `STREAMIO_ROLES` from `service-config.cmd`. On a split deployment, set that value or pass `gateway` or `manager`. The first run creates any missing `service.env` and stops so that you can fill it in. Run it again to install and start the services. Healthy services are left alone, so repeating it is safe. `check` changes nothing, and `check json` also prints a `STREAMIO-REPORT` line for automation. With `STREAMIO_NO_PAUSE=1` the script never pauses or asks for elevation, so start it from an elevated process.

The `.cmd` files are the supported entry points. `streamio-setup.exe` is a Windows GUI program, so PowerShell waits for it and receives its output only in a pipeline, for example `.\streamio-setup.exe --version | Out-String`. `--self-test` builds the setup window without showing it or starting anything.

| Exit code | Meaning |
| --- | --- |
| 0 | The services are running, or every check passed |
| 1 | An error occurred, or a check failed |
| 2 | Settings need to be filled in or corrected before the next run |

The entry points do not install PostgreSQL or Redis. To start existing local services first, list their Windows service names in `STREAMIO_DEPENDENCY_SERVICES`, separated by one space. Startup types are never changed. `start-streamio.cmd` never opens the firewall. Use the Firewall page of the setup window or `add-firewall-rule.cmd`. A running service keeps its old settings until you restart it after editing `service.env`.

The setup window validates `service.env` with the installed program before replacing it, and keeps comments, untouched lines and access permissions. Unfinished settings can be saved only while the service is not installed. In `service-config.cmd` it accepts only known settings with a restricted set of values.

#### Individual steps

Run the following in an elevated Command Prompt in the extracted folder. Use only the relevant role on each host. The default role is `gateway`. Install the manager on the host with the interactive Windows logons.

```bat
service-control.cmd init gateway
service-control.cmd init manager
```

Edit the generated `%ProgramData%\Streamio\gateway\service.env` and `%ProgramData%\Streamio\manager\service.env` in an elevated editor. Repeating `init` preserves existing site files and the manager's host UUID. Use UTF-8, one literal `KEY=value` per line, without shell quoting. Lines beginning with `#` are comments. Keep `WINDOWS_USERS` on a single line. Both services need the same `VDI_SECRET`. The gateway also needs a different `JWT_SECRET`, PostgreSQL, Redis and OIDC settings. Set the real browser origin and callback URL. For separate hosts, replace the loopback URLs with reachable addresses on your protected network. The installer passes only paths and ports to NSSM. Direct launches without `STREAMIO_CONFIG_FILE` still use environment variables.

```bat
service-control.cmd check gateway
service-control.cmd check manager
install-service.cmd gateway
install-service.cmd manager
service-control.cmd status manager
service-control.cmd logs gateway
```

`check` validates local settings without connecting to external services. Installation uses delayed automatic startup, restarts failed processes with backoff, and rotates stdout and stderr under the role's `logs` directory. The gateway uses the [Windows virtual service account](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/nf-winsvc-changeserviceconfigw) `NT SERVICE\StreamioGateway`. The manager runs as LocalSystem. Only the manager launches per-user desktop processes. An installation is healthy when the expected child process owns its port and the gateway returns 200 at `/healthz` or the manager rejects an unauthenticated request to `/api/sessions` with 401.

Reinstalling stops and recreates that role's service. If the port is busy, the service stays installed and stopped. Free the port and use `service-control.cmd start manager` or change the port in `service-config.cmd`, adjust your URLs, reinstall and reapply any firewall rule. To move an installation, run `uninstall-service.cmd manager` or `uninstall-service.cmd gateway` from the old folder first. Uninstall removes only that service and its named firewall rules. Settings and logs remain. Preserve local changes to `service-config.cmd` across upgrades. Never put secrets in that script.

#### Foreground mode

Stop the corresponding service first. Run `run-console.cmd gateway` or `run-console.cmd manager` from an account with read access to the private file. This uses the same working directory, port and configuration under the current account. The manager needs LocalSystem privileges to attach to a Windows logon. Use Ctrl+C to finish, then start the service again. Use `service-control.cmd restart gateway` after editing gateway secrets. Set `RUN_CONSOLE_NO_PAUSE=1` for unattended use and `STREAMIO_NO_PAUSE=1` to suppress pauses on other command errors.

On a trusted development PC without an installed manager, `run-console.cmd local` explicitly opts into unauthenticated loopback-only streaming at `http://127.0.0.1:8123/`. Never use this mode on a shared host. It cannot be installed as a service.

#### Inbound Windows firewall rules

Installing a service does not open ports. Skip the manager rule when the gateway is on the same host. For separate hosts, replace the documentation addresses below with your client subnet and the **single gateway IPv4 address**. Run each command on the host receiving that traffic.

```bat
add-firewall-rule.cmd 8080 192.0.2.0/24
add-firewall-rule.cmd manager 192.0.2.5 9100
```

The gateway defaults to `GATEWAY_PORT=8080` and `LocalSubnet`. It refuses ports reserved for management and streaming. The manager defaults to `SESSION_MANAGER_PORT=9100` and also allows the specified gateway to reach `streamio.exe` on TCP 9001–9999. These [inbound rules](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/netsh-advfirewall) apply on Domain and Private profiles. Rerunning replaces the named rules. Remove them with `remove-firewall-rule.cmd gateway` or `remove-firewall-rule.cmd manager`. These rules cover HTTP and WebSocket traffic. WebRTC media connectivity and any TURN requirements depend on the network.

### Upgrade and verification

Upgrade gateway, manager and backends together. Stop legacy backends, scheduled tasks and input helpers first. Retire the old shared credentials and rotate any secrets previously stored in startup scripts or environment dumps. Review existing scheduled tasks, `C:\ProgramData\Streamio\start-backend-*.bat` and `backend-diag-*.txt` under `C:\build`, `C:\Users\Public` and `C:\Windows\Temp`. This upgrade does not remove files, tasks or accounts. Reconnect from the portal after upgrading.

Set `GATEWAY_ORIGIN` to the exact browser origin, including scheme and non-default port. Redis holds a separate grant per browser login. A new login in the same browser or logout revokes the previous grant. Active streams recheck the grant and host assignment every five seconds and close on a failed check. Existing cookies issued by older builds require a fresh login.

Run `cargo test --locked --workspace`. For a two-user smoke test, run `query session` and `Get-Process streamio -IncludeUserName | Select-Object Id,SessionId,UserName` as an administrator. Confirm different expected accounts and session IDs. Type different text into each user's editor and verify independent focus, profile directories and clipboard. Disconnect A, reconnect A, then sign A out of Windows. B must remain unaffected and A must be refused until a new logon exists. Verify anonymous manager requests and attempts to reuse another user's ticket fail. With A streaming in one tab, log out in a second tab and verify that A's stream stops and B remains connected. Repeat after removing A's host assignment.

### Local standalone development

```bash
STREAMIO_DEV_NO_AUTH=1 ./streamio
# Open http://127.0.0.1:8123 on the same computer
```

Only use this mode on a trusted development machine. The unauthenticated server binds to loopback. Managed sessions always require authentication.

### Docker Compose (gateway, Postgres and Redis)

For development or single-user gateway mode:

1. Create `.env` and fill in the secrets and OIDC credentials.
```bash
JWT_SECRET=<independent-random-cookie-key>
VDI_SECRET=<independent-random-manager-key>
OIDC_ISSUER_URL=https://accounts.google.com
OIDC_CLIENT_ID=your-client-id.apps.googleusercontent.com
OIDC_CLIENT_SECRET=your-client-secret
OIDC_REDIRECT_URI=http://localhost:8080/auth/callback
GATEWAY_ORIGIN=http://localhost:8080
ADMIN_SUBS=google-subject-id-of-admin-user
```

2. Start:
```bash
docker compose up
```

3. Open http://localhost:8080 — redirects to OIDC provider login.

---

## Building from Source

### Prerequisites

**Rust:**
```bash
curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh
```

**macOS:**
```bash
brew install gstreamer libnice-gstreamer pkgconf
```

**Ubuntu/Debian:**
```bash
sudo apt install -y \
    libgstreamer1.0-dev libgstreamer-plugins-base1.0-dev \
    gstreamer1.0-plugins-base gstreamer1.0-plugins-good \
    gstreamer1.0-plugins-bad gstreamer1.0-plugins-ugly \
    gstreamer1.0-nice libglib2.0-dev pkg-config
```

**Windows:**
- Install [GStreamer MSVC x86_64](https://gstreamer.freedesktop.org/download/) to `C:\gstreamer\1.0\msvc_x86_64\`
- Install [Visual Studio Build Tools](https://visualstudio.microsoft.com/visual-cpp-build-tools/) with C++ workload
- Install [Windows Driver Kit (WDK)](https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk) for building drivers
- Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) for building the setup program

### Build

```bash
# All crates
cargo build --release --workspace

# Individual crates
cargo build --release -p streamio                    # backend
cargo build --release -p streamio-gateway            # gateway
cargo build --release -p streamio-session-manager    # session manager
cargo build --release -p display-ctl                 # virtual display CLI
```

### Build the setup program (Windows only)

```powershell
dotnet test setup/StreamioSetup.slnx -c Release
dotnet publish setup/StreamioSetup -p:PublishProfile=release -o dist/setup
```

Copy everything in `dist/setup` and `deploy/windows` beside the Rust executables. One test compares the settings with the gateway and session manager in `target/release` and is skipped until they are built.

### Build Drivers (Windows only)

Drivers require WDK and must be code-signed (or test-signed with `bcdedit /set testsigning on`).

```cmd
cd driver\vhid
build.bat

cd driver\display
build.bat
```

### Create a Self-Contained Bundle (macOS/Linux)

```bash
./bundle.sh   # requires patchelf on Linux: sudo apt install patchelf
```

Produces a `dist/` directory with the binary and all GStreamer shared libraries bundled — no system dependencies required at runtime.

---

## Configuration Reference

### Backend (`streamio`)

| Variable | Default | Description |
|----------|---------|-------------|
| `PORT` | `8123` | HTTP server port |
| `FPS` | `30` | Screen capture framerate |
| `DISPLAY_INDEX` | `0` | Virtual display index to capture |
| `SESSION_ID` | _(empty)_ | Session ID bound to `OWNER_SUB` by the manager |
| `ENABLE_AUDIO` | `0` | Set to `1` to enable audio capture/playback |
| `BACKEND_TOKEN_SECRET` | _(empty)_ | Managed session key derived by the manager. Never use `VDI_SECRET` here |
| `GATEWAY_URL` | _(empty)_ | Gateway URL for self-registration |
| `BACKEND_ID` | _(empty)_ | UUID identifying this instance |
| `GATEWAY_ORIGIN` | _(empty)_ | CORS allowed origin. Empty = all origins (dev mode) |
| `STREAMIO_LOG_FILE` | _(empty)_ | Write logs to this file (in addition to stderr) |

### Session Manager (`streamio-session-manager`)

| Variable | Default | Description |
|----------|---------|-------------|
| `SESSION_MANAGER_PORT` | `9100` | REST API port |
| `BACKEND_PATH` | `C:\Program Files\Streamio\streamio.exe` | Path to backend executable |
| `VDI_SECRET` | required | Service-only signing secret shared with the gateway |
| `WINDOWS_USERS` | required on Windows | Unique OIDC subject to Windows SID mappings |
| `GATEWAY_URL` | _(empty)_ | Gateway URL for host registration |

### Gateway (`streamio-gateway`)

| Variable | Default | Required | Description |
|----------|---------|----------|-------------|
| `GATEWAY_PORT` | `8080` | No | HTTP listen port |
| `GATEWAY_ORIGIN` | `http://localhost:8080` | No | Public URL (CORS + cookie domain) |
| `JWT_SECRET` | — | **Yes** | Browser cookie signing key |
| `VDI_SECRET` | — | **Yes** | Independent manager authentication key |
| `STREAMIO_LEGACY_POOL` | `0` | No | Set to `1` only for legacy shared desktops. This enables `/stream`, `/ws` and signed `/internal/register` outside the isolated VDI flow |
| `DATABASE_URL` | — | **Yes** | PostgreSQL connection string |
| `REDIS_URL` | `redis://127.0.0.1/` | No | Redis connection string |
| `OIDC_ISSUER_URL` | — | **Yes** | OIDC discovery URL |
| `OIDC_CLIENT_ID` | — | **Yes** | OAuth2 client ID |
| `OIDC_CLIENT_SECRET` | — | **Yes** | OAuth2 client secret |
| `OIDC_REDIRECT_URI` | — | **Yes** | OAuth2 callback URL |
| `ADMIN_SUBS` | _(empty)_ | No | Comma-separated OIDC `sub` values for admin access |
| `KUBEVIRT_ENABLED` | `false` | No | Enable KubeVirt VM provisioning |
| `KUBEVIRT_NAMESPACE` | `vdi` | No | Kubernetes namespace for VMs |
| `DEFAULT_BASE_PVC` | — | No | Base PVC for DataVolume cloning (required for auto-provisioning) |

---

## OIDC Setup

The gateway uses **Authorization Code flow with PKCE**. Works with any standard OIDC provider.

### Google

1. Go to [Google Cloud Console](https://console.cloud.google.com/) → APIs & Services → Credentials
2. Create OAuth 2.0 Client ID (Web application)
3. Add callback URL: `https://your-gateway.example.com/auth/callback`
4. Set `OIDC_ISSUER_URL=https://accounts.google.com`

### Keycloak

```
OIDC_ISSUER_URL=https://keycloak.example.com/realms/your-realm
OIDC_CLIENT_ID=streamio
```

### Finding your admin `sub`

After logging in, decode the `sid` cookie (base64-decode the middle JWT segment). The `sub` field is the value for `ADMIN_SUBS`.

---

## Admin Panel

Navigate to `/admin` (requires admin role). Also available as REST API:

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/admin/api/backends` | List backends with health status |
| `POST` | `/admin/api/backends/provision` | Provision a KubeVirt VM |
| `GET` | `/admin/api/users` | List user → backend assignments |
| `POST` | `/admin/api/assignments` | Assign user to backend |
| `DELETE` | `/admin/api/assignments/:sub` | Remove assignment |
| `POST` | `/admin/api/vms/:id/start` | Start a VM |
| `POST` | `/admin/api/vms/:id/stop` | Stop a VM |
| `DELETE` | `/admin/api/vms/:id` | Delete VM and storage |
| `GET` | `/admin/api/vms/:id/state` | Query VM power state |
| `POST` | `/admin/api/sessions/:id/shadow` | Shadow a user's session |

---

## KubeVirt Deployment

For cloud deployments where each user gets a full VM instead of a shared host.

### Setup

```bash
# 1. Create RBAC
kubectl apply -f deploy/kubevirt-rbac.yaml

# 2. Import base image
kubectl apply -f deploy/ubuntu-base-datavolume.yaml
kubectl get datavolume -n vdi -w  # wait for Succeeded

# 3. Deploy gateway with KubeVirt enabled
# Add to your deployment: KUBEVIRT_ENABLED=true, DEFAULT_BASE_PVC=ubuntu-22.04-base
```

### Auto-provisioning flow

1. User logs in for the first time → gateway creates DataVolume (clone of base image) + VirtualMachine
2. VM boots → cloud-init runs → streamio agent starts → calls `POST /internal/register`
3. Gateway polls until backend is healthy → user gets their stream
4. On subsequent logins, if VM was stopped, gateway wakes it automatically

---

## Project Structure

```
streamio/
├── Cargo.toml                  # workspace: backend, gateway, types, service, display-ctl, session-manager
├── backend/                    # screen capture + WebRTC streaming (one per user)
│   └── src/
│       ├── main.rs             # GStreamer init, plugin validation
│       ├── screen_capture.rs   # GStreamer pipeline, DXGI handover
│       ├── screen_server.rs    # Axum HTTP/WS server, pipeline lifecycle
│       └── input.rs            # Input forwarding (enigo + named pipe)
├── gateway/                    # OIDC auth, WebSocket proxy, admin panel
│   ├── src/
│   │   ├── auth.rs             # OIDC login/callback/logout
│   │   ├── session.rs          # JWT issue/verify
│   │   ├── middleware.rs       # RequireSession, RequireAdmin extractors
│   │   ├── registry.rs         # Backend pool, health polling, assignment
│   │   ├── proxy.rs            # WebSocket splice (browser ↔ backend)
│   │   ├── admin.rs            # Admin REST API + UI
│   │   ├── provisioner.rs      # KubeVirt VM provisioner
│   │   └── main.rs             # Router, DB/Redis init
│   └── migrations/             # PostgreSQL schema
├── session-manager/            # Windows service — multi-session orchestrator
│   └── src/
│       ├── main.rs             # Service entry, HTTP API, session lifecycle
│       ├── windows.rs          # Windows session admission and lifecycle
│       ├── windows_process.rs  # WTS token validation, process and job management
│       └── api.rs              # Unix session handlers
├── setup/                      # .NET 10 Windows setup program (streamio-setup.exe)
│   ├── StreamioSetup.Core/     # Settings, checks, services and firewall
│   ├── StreamioSetup/          # Command line entry and WPF window
│   └── StreamioSetup.Tests/    # xUnit tests
├── types/                      # Shared types (InputEvent, SignalingMessage, etc.)
├── display-ctl/                # CLI for virtual display management
├── service/                    # Legacy input helper (being replaced by session-manager)
├── driver/
│   ├── vhid/                   # KMDF VHF virtual HID driver
│   └── display/                # IddCx UMDF2 virtual display driver
├── client/
│   ├── screen.html             # Browser streaming UI
│   └── admin.html              # Admin panel UI
├── deploy/                     # Kubernetes manifests, Windows deployment scripts (windows/)
├── docker-compose.yml          # Local dev environment
└── bundle.sh                   # macOS/Linux self-contained bundle script
```

---

## License

The Streamio source code is licensed under the **Apache License 2.0**. See [LICENSE](LICENSE) for details.

The pre-built binary bundles include GStreamer plugins and third-party libraries under their own licenses (LGPL-2.1+, GPL-2.0, BSD). In particular, the inclusion of x264 (GPL-2.0) means the bundled distribution as a whole is subject to the terms of the **GNU General Public License v2.0**. See [COPYING](COPYING) for the full GPL-2.0 text.
