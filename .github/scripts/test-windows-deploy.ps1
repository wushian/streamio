# Run this only on a fresh extraction created by package-windows.ps1.
# Real executables are used for version, configuration and loopback checks.
# Administrative operations run only against stubs in a separate directory.
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$oldPause = $env:RUN_CONSOLE_NO_PAUSE
$oldBatch = $env:STREAMIO_NO_PAUSE
$original = Get-Location
$env:RUN_CONSOLE_NO_PAUSE = '1'
$env:STREAMIO_NO_PAUSE = '1'
$lab = Join-Path (Split-Path -Parent $Directory) "Streamio test ! ($([guid]::NewGuid()))"
New-Item -ItemType Directory -Path $lab | Out-Null

function Test-Batch([string]$Command, [int]$Code, [string]$Pattern) {
    $output = & "$env:SystemRoot\System32\cmd.exe" /d /v:off /c ".\$Command < nul" 2>&1 | Out-String
    if ($LASTEXITCODE -ne $Code -or $output -notmatch $Pattern) {
        throw "$Command expected $Code and $Pattern, received $LASTEXITCODE $output"
    }
    $script:lastOutput = $output
    $global:LASTEXITCODE = 0
    Write-Host "PASS $Command"
}

function Set-TestPorts([int]$Port) {
    $text = (Get-Content -LiteralPath "$Directory\service-config.cmd" -Raw).
        Replace('%ProgramData%\Streamio', "$lab\site").
        Replace('GATEWAY_PORT=8080', "GATEWAY_PORT=$Port").
        Replace('SESSION_MANAGER_PORT=9100', "SESSION_MANAGER_PORT=$Port").
        Replace('STREAMIO_LOCAL_PORT=8123', "STREAMIO_LOCAL_PORT=$Port")
    Set-Content -LiteralPath '.\service-config.cmd' -Value $text -Encoding Ascii
}

try {
    Set-Location -LiteralPath $Directory
    Test-Batch 'get-nssm.cmd' 0 'Verified NSSM'
    foreach ($mode in 'gateway','manager','local') {
        Test-Batch "run-console.cmd $mode --version" 0 ([regex]::Escape(" $Version"))
    }
    foreach ($value in 'abc','0','65536') {
        Test-Batch "add-firewall-rule.cmd $value" 1 'Invalid port'
    }
    Test-Batch 'add-firewall-rule.cmd manager any' 1 'gateway IPv4'
    Test-Batch 'add-firewall-rule.cmd manager 192.0.2.0/24' 1 'gateway IPv4'
    Test-Batch 'add-firewall-rule.cmd 9100' 1 'private'
    Test-Batch 'add-firewall-rule.cmd 9001' 1 'private'
    Test-Batch 'add-firewall-rule.cmd 8080 0.0.0.0/0' 1 'gateway IPv4'
    Test-Batch 'install-service.cmd local' 1 'console-only'
    # Only argument errors are safe here. A CI runner is an administrator on a real machine.
    Test-Batch 'start-streamio.cmd local' 1 'start-streamio.cmd \[check'
    Test-Batch 'start-streamio.cmd gateway bogus' 1 'start-streamio.cmd \[check'
    Test-Batch 'start-streamio.cmd check json local' 1 'start-streamio.cmd \[check'

    $live = Join-Path $lab 'live'
    New-Item -ItemType Directory -Path $live | Out-Null
    Set-Location -LiteralPath $live
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File) {
        if ($file.Name -ne 'nssm.exe') { Copy-Item -LiteralPath $file.FullName -Destination $live }
    }
    Copy-Item -LiteralPath "$Directory\lib" -Destination $live -Recurse
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $socket.Start()
    $port = $socket.LocalEndpoint.Port
    $socket.Stop()
    Set-TestPorts $port
    Test-Batch 'service-control.cmd check manager' 1 'Missing'
    foreach ($role in 'gateway','manager') {
        $folder = New-Item -ItemType Directory -Path "$lab\site\$role" -Force
        $path = Join-Path $folder.FullName 'service.env'
        $config = Get-Content -LiteralPath ".\$role.env.example" -Raw
        $config = $config.Replace('VDI_SECRET=',"VDI_SECRET=$([guid]::NewGuid())")
        $config = $config.Replace('HOST_ID=',"HOST_ID=$([guid]::NewGuid())")
        $config = $config.Replace('WINDOWS_USERS=[]','WINDOWS_USERS=[{"sub":"test!&%=","sid":"S-1-5-21-1-2-3-1001"}]')
        $config = $config.Replace('JWT_SECRET=',"JWT_SECRET=$([guid]::NewGuid())")
        $config = $config.Replace('DATABASE_URL=','DATABASE_URL=postgres://127.0.0.1/test')
        $config = $config.Replace('OIDC_ISSUER_URL=','OIDC_ISSUER_URL=https://id.example.invalid')
        $config = $config.Replace('OIDC_CLIENT_ID=','OIDC_CLIENT_ID=test')
        $config = $config.Replace('OIDC_CLIENT_SECRET=','OIDC_CLIENT_SECRET=literal!%&=test')
        Set-Content -LiteralPath $path -Value $config -Encoding utf8
        Test-Batch "service-control.cmd check $role" 0 'configuration OK'
        Add-Content -LiteralPath $path -Value 'VDI_SECRET=duplicate'
        Test-Batch "service-control.cmd check $role" 1 'duplicate'
    }

    # Never connect to a real host, session or identity provider.
    $process = Start-Process -FilePath "$env:SystemRoot\System32\cmd.exe" -WindowStyle Hidden -PassThru -WorkingDirectory $live -ArgumentList '/d /v:off /c .\run-console.cmd local < nul' -RedirectStandardOutput "$lab\stdout.txt" -RedirectStandardError "$lab\stderr.txt"
    try {
        $ok = $false
        for ($i = 0; $i -lt 90 -and !$process.HasExited; $i++) {
            Start-Sleep -Milliseconds 500
            try {
                $res = Invoke-WebRequest "http://127.0.0.1:$port/healthz" -NoProxy -TimeoutSec 2 -UseBasicParsing
                if ($res.StatusCode -eq 200) { $ok = $true; break }
            } catch { continue }
        }
        if (!$ok) { throw "Local console failed. Inspect $lab\stdout.txt and stderr.txt." }
        Test-Batch 'run-console.cmd local' 1 'in use by PID'
        Write-Host "PASS local console HTTP 200 on 127.0.0.1:$port"
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }

    Set-Location -LiteralPath $lab
    Get-ChildItem -LiteralPath $Directory -File | Where-Object Extension -in '.cmd','.ps1','.example' |
        Copy-Item -Destination $lab
    # These are genuine console executables, so argument splitting is exercised.
    @'
using System;
using System.IO;
public class Stub {
    public static int Main(string[] args) {
        var file = Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs()[0]);
        File.AppendAllText("calls.log", file + " <" + String.Join("> <", args) + ">" + Environment.NewLine);
        if (args.Length > 0 && args[0] == "remove") File.WriteAllText("state", "Missing");
        return Array.IndexOf(args, "--fail") >= 0 ? 17 : 0;
    }
}
'@ | Set-Content -LiteralPath '.\Stub.cs' -Encoding Ascii
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command 'Add-Type -TypeDefinition (Get-Content -LiteralPath .\Stub.cs -Raw) -OutputAssembly (Join-Path $PWD nssm.exe) -OutputType ConsoleApplication'
    if ($LASTEXITCODE) { throw 'Stub compilation failed' }
    foreach ($stub in 'test-netsh','test-sc','streamio','streamio-gateway','streamio-session-manager') {
        Copy-Item -LiteralPath '.\nssm.exe' -Destination ".\$stub.exe"
    }
    Test-Batch 'get-nssm.cmd' 1 'SHA-256 mismatch'
    Set-Content -LiteralPath '.\get-nssm.ps1' -Value 'return'
    $originalScript = Get-Content -LiteralPath '.\streamio-service.ps1' -Raw
    $body = $originalScript.Replace('$system\netsh.exe','$root\test-netsh.exe').Replace('$system\sc.exe','$root\test-sc.exe')
    $hooks = @'
function Assert-Administrator {}
function Assert-OwnedService {}
function Assert-InstalledSettings { if (Test-Path -LiteralPath "$root\drift") { throw 'Service settings changed.' } }
function Assert-PrivatePath {}
function Set-RoleAccess {}
function Confirm-RoleHealth {}
function Start-Sleep {}
function Get-RoleStatus { (Get-Content -LiteralPath "$root\state" -Raw).Trim() }
function Test-TcpEndpoint { !(Test-Path -LiteralPath "$root\deps-down") }
function Test-LocalEndpoint { Test-Path -LiteralPath "$root\healthy" }
function Get-ServiceState($ServiceName) {
    if ($ServiceName -like 'Streamio*') { return (Get-Content -LiteralPath "$root\state" -Raw).Trim() }
    if ((Get-Content -LiteralPath "$root\calls.log" -Raw) -match "test-sc <start> <$ServiceName>") { return 'Running' }
    (Get-Content -LiteralPath "$root\dep-state" -Raw).Trim()
}
'@
    $point = 'Set-Location -LiteralPath $root'
    if (!$body.Contains($point) -or !$body.Contains('test-netsh.exe') -or !$body.Contains('test-sc.exe') -or $body.Contains('$system\netsh.exe') -or $body.Contains('$system\sc.exe')) {
        throw 'Refusing to run without test fixtures.'
    }
    $body.Replace($point,($point+[char]10+$hooks+[char]10)) | Set-Content -LiteralPath '.\streamio-service.ps1' -Encoding Ascii
    Set-TestPorts $port
    # Run init twice on a new data directory to confirm upgrades retain the host ID.
    $site = Join-Path $lab 'site'
    $fresh = Join-Path $lab 'fresh'
    (Get-Content -LiteralPath '.\service-config.cmd' -Raw).Replace($site,$fresh) |
        Set-Content -LiteralPath '.\service-config.cmd' -Encoding Ascii
    Test-Batch 'service-control.cmd init manager' 0 'Fill in'
    $first = (Get-FileHash -LiteralPath "$fresh\manager\service.env").Hash
    if (!(Select-String -LiteralPath "$fresh\manager\service.env" -Pattern '^HOST_ID=[0-9a-f-]{36}$')) {
        throw 'Missing stable manager host ID.'
    }
    Test-Batch 'service-control.cmd init manager' 0 'Keeping'
    if ((Get-FileHash -LiteralPath "$fresh\manager\service.env").Hash -ne $first) {
        throw 'Initialization overwrote existing settings.'
    }
    Set-TestPorts $port
    Set-Content -LiteralPath '.\state' -Value 'StartPending'
    Test-Batch 'run-console.cmd gateway' 1 'not stopped'
    Set-Content -LiteralPath '.\state' -Value 'Running'
    Test-Batch 'service-control.cmd status manager' 0 'Running'
    Test-Batch 'service-control.cmd logs gateway' 0 'service-stderr.log'
    Test-Batch 'install-service.cmd gateway' 0 'Installed StreamioGateway'
    Test-Batch 'install-service.cmd manager' 0 'Installed StreamioSessionManager'
    Test-Batch 'run-console.cmd manager --fail "arg with spaces"' 17 'code 17'
    Test-Batch 'add-firewall-rule.cmd 8080 192.0.2.0/24' 0 'allows TCP 8080'
    Test-Batch 'add-firewall-rule.cmd 8081 192.0.2.0/24' 0 'allows TCP 8081'
    Test-Batch 'add-firewall-rule.cmd manager 192.0.2.5 9100' 0 '9001-9999'
    Test-Batch 'remove-firewall-rule.cmd manager' 0 'Removed rule'
    Set-Content -LiteralPath '.\state' -Value 'Running'
    Test-Batch 'uninstall-service.cmd manager' 0 'Removed StreamioSessionManager'
    $calls = Get-Content -LiteralPath '.\calls.log' -Raw
    foreach ($expected in @(
        'nssm <stop> <StreamioGateway>', 'nssm <remove> <StreamioGateway> <confirm>',
        "nssm <install> <StreamioGateway> <$lab\streamio-gateway.exe>",
        "nssm <set> <StreamioGateway> <AppDirectory> <$lab>",
        'nssm <set> <StreamioGateway> <DisplayName> <Streamio Gateway>',
        'test-sc <config> <StreamioGateway> <obj=> <NT SERVICE\StreamioGateway>',
        'nssm <set> <StreamioSessionManager> <AppExit> <Default> <Restart>',
        "<AppEnvironmentExtra> <STREAMIO_CONFIG_FILE=$lab\site\manager\service.env> <SESSION_MANAGER_PORT=$port> <BACKEND_PATH=$lab\streamio.exe>",
        'nssm <start> <StreamioSessionManager>', 'streamio-session-manager <--fail> <arg with spaces>',
        '<localport=8080> <remoteip=192.0.2.0/24>', '<localport=9100> <remoteip=192.0.2.5>',
        '<localport=9001-9999> <remoteip=192.0.2.5>', "<program=$lab\streamio.exe>"
    )) {
        if (!$calls.Contains($expected)) { throw "Unexpected stub arguments. Expected $expected in $lab\calls.log" }
    }
    if ($calls -match 'JWT_SECRET|VDI_SECRET|WINDOWS_USERS|OIDC_CLIENT_SECRET|DATABASE_URL') {
        throw 'Secret-bearing arguments in service setup.'
    }
    if ([regex]::Matches($calls, 'test-netsh <advfirewall> <firewall> <delete> <rule> <name=Streamio Gateway TCP>').Count -ne 2) {
        throw 'Gateway rules did not use the same name across port changes.'
    }
    Set-Content -LiteralPath '.\calls.log' -Value ''
    $socket.Start()
    try {
        Set-TestPorts $socket.LocalEndpoint.Port
        Test-Batch 'install-service.cmd gateway' 1 'in use by PID'
        Test-Batch 'service-control.cmd start manager' 1 'in use by PID'
        if (Select-String -LiteralPath '.\calls.log' -Pattern '^nssm <start>' -CaseSensitive) {
            throw 'Service start attempted on an occupied port.'
        }
    } finally { $socket.Stop() }

    # The one-command entry point, against the same stubs and a new data directory.
    New-Item -ItemType Directory -Path "$lab\lib\gstreamer-1.0" -Force | Out-Null
    $up = Join-Path $lab 'up'
    function Set-UpConfig([int]$Port, [string]$Roles = 'gateway manager', [string]$Services = '') {
        Set-TestPorts $Port
        $text = (Get-Content -LiteralPath '.\service-config.cmd' -Raw).Replace($site,$up).
            Replace('STREAMIO_ROLES=gateway manager', "STREAMIO_ROLES=$Roles").
            Replace('STREAMIO_DEPENDENCY_SERVICES=', "STREAMIO_DEPENDENCY_SERVICES=$Services")
        Set-Content -LiteralPath '.\service-config.cmd' -Value $text -Encoding Ascii
    }
    # Run one case from a clean call log. $Present must appear in this order. $Absent must not appear.
    function Test-Up([string]$Command, [string]$State, [int]$Code, [string]$Pattern, [string[]]$Present, [string[]]$Absent) {
        Set-Content -LiteralPath '.\state' -Value $State
        Set-Content -LiteralPath '.\calls.log' -Value ''
        Test-Batch $Command $Code $Pattern
        $calls = Get-Content -LiteralPath '.\calls.log' -Raw
        $from = 0
        foreach ($text in $Present) {
            $at = $calls.IndexOf($text, $from, [StringComparison]::Ordinal)
            if ($at -lt 0) { throw "$Command did not call $text in order. $calls" }
            $from = $at + $text.Length
        }
        foreach ($text in $Absent) {
            if ($calls.Contains($text)) { throw "$Command must not call $text. $calls" }
        }
        if ($calls -match 'JWT_SECRET|VDI_SECRET|WINDOWS_USERS|OIDC_CLIENT_SECRET|DATABASE_URL|secret-pass') {
            throw "Secret-bearing arguments from $Command."
        }
        if ($script:lastOutput.Contains('secret-pass')) { throw "$Command printed a setting value." }
    }
    $changes = 'nssm <install>','nssm <start>','nssm <stop>','nssm <remove>','nssm <set>'

    Set-UpConfig $port
    Test-Up 'start-streamio.cmd' 'Missing' 2 'ACTION REQUIRED' @() $changes
    foreach ($role in 'gateway','manager') {
        if (!(Test-Path -LiteralPath "$up\$role\service.env" -PathType Leaf)) { throw "No $role template was created." }
    }
    Test-Up 'start-streamio.cmd' 'Missing' 0 'StreamioSessionManager - ' @(
        'nssm <install> <StreamioGateway>', 'nssm <start> <StreamioGateway>',
        'nssm <install> <StreamioSessionManager>', 'nssm <start> <StreamioSessionManager>') @()
    Test-Up 'start-streamio.cmd' 'Running' 0 'already running' @() $changes
    Test-Up 'start-streamio.cmd gateway' 'Stopped' 0 'StreamioGateway - ' @('nssm <start> <StreamioGateway>') @('nssm <install>','StreamioSessionManager')
    New-Item -ItemType File -Path '.\drift' | Out-Null
    Test-Up 'start-streamio.cmd manager' 'Running' 0 'Installed StreamioSessionManager' @(
        'nssm <remove> <StreamioSessionManager> <confirm>', 'nssm <install> <StreamioSessionManager>') @('StreamioGateway')
    Remove-Item -LiteralPath '.\drift'

    $gatewayEnv = (Get-Content -LiteralPath "$up\gateway\service.env" -Raw) -replace '(?m)^DATABASE_URL=[^\r\n]*', 'DATABASE_URL=postgres://user:secret-pass@db.example.invalid:5433/test'
    Set-Content -LiteralPath "$up\gateway\service.env" -Value $gatewayEnv -Encoding utf8
    New-Item -ItemType File -Path '.\deps-down' | Out-Null
    Test-Up 'start-streamio.cmd gateway' 'Stopped' 1 'PostgreSQL db\.example\.invalid:5433' @() @('nssm <')
    Remove-Item -LiteralPath '.\deps-down'

    Set-UpConfig $port 'manager'
    Test-Up 'start-streamio.cmd' 'Stopped' 0 'StreamioSessionManager - ' @('nssm <start> <StreamioSessionManager>') @('StreamioGateway')
    $socket.Start()
    try {
        Set-UpConfig $socket.LocalEndpoint.Port
        Test-Up 'start-streamio.cmd gateway' 'Missing' 1 'in use by PID' @() @('nssm <install>','nssm <start>')
    } finally { $socket.Stop() }

    Set-UpConfig $port 'gateway manager' 'DepSvc'
    Set-Content -LiteralPath '.\dep-state' -Value 'Stopped'
    Test-Up 'start-streamio.cmd gateway' 'Stopped' 0 'Starting DepSvc' @('test-sc <start> <DepSvc>','nssm <start> <StreamioGateway>') @()
    Set-Content -LiteralPath '.\dep-state' -Value 'Disabled'
    Test-Up 'start-streamio.cmd gateway' 'Stopped' 1 'DepSvc' @() @('test-sc <start>','nssm <start>')

    Set-UpConfig $port
    New-Item -ItemType File -Path '.\healthy' | Out-Null
    Test-Up 'start-streamio.cmd check json' 'Running' 0 'STREAMIO-REPORT ' @() $changes
    $last = $script:lastOutput.TrimEnd().Split([char]10)[-1].Trim()
    if (!$last.StartsWith('STREAMIO-REPORT ', [StringComparison]::Ordinal)) { throw "The report is not the last line. $last" }
    if ($script:lastOutput -match '[^\x00-\x7F]') { throw 'The report is not plain ASCII.' }
    $report = $last.Substring(16) | ConvertFrom-Json
    if ($report.version -ne 1 -or @($report.roles).Count -ne 2 -or @($report.roles | Where-Object status -ne 'Running').Count -or
        $report.settings.GATEWAY_PORT -ne "$port" -or !@($report.checks).Count -or !@($report.roles[0].checks).Count) {
        throw "Unexpected report. $last"
    }
    New-Item -ItemType File -Path '.\deps-down' | Out-Null
    Test-Up 'start-streamio.cmd check gateway' 'Running' 1 '\[fail\] gateway dependency - PostgreSQL' @() $changes
    Test-Up 'start-streamio.cmd check manager' 'Running' 0 "\[warn\] manager dependency - Gateway 127\.0\.0\.1:$port " @() $changes
    Write-Host 'PASS start-streamio.cmd setup, order, drift, dependencies, split roles, occupied port and read-only report'
    Write-Host 'PASS isolated NSSM and firewall stubs, argument boundaries, occupied port guards'
} finally {
    Set-Location -LiteralPath $original.Path
    $env:RUN_CONSOLE_NO_PAUSE = $oldPause
    $env:STREAMIO_NO_PAUSE = $oldBatch
}
$global:LASTEXITCODE = 0
