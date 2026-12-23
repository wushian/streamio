@echo off
rem Use the inbox Windows PowerShell modules even when launched through pwsh.
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
rem Non-secret settings only. See README.md before changing ports or moving files.
rem Each service has a separate private service.env under the data directory.
set "STREAMIO_DATA=%ProgramData%\Streamio"
set "GATEWAY_PORT=8080"
set "SESSION_MANAGER_PORT=9100"
set "STREAMIO_LOCAL_PORT=8123"
rem Default for add-firewall-rule.cmd. Manager rules require a gateway IP argument.
set "STREAMIO_CLIENTS=LocalSubnet"
rem Roles handled by start-streamio.cmd without arguments. Use one role on a split deployment.
set "STREAMIO_ROLES=gateway manager"
rem Optional. Existing local Windows services (for example PostgreSQL, Redis) that start-streamio.cmd starts first.
set "STREAMIO_DEPENDENCY_SERVICES="
exit /b 0
