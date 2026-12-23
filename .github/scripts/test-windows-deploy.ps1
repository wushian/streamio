# Run this only on a fresh extraction created by package-windows.ps1.
# Real executables are used for version, configuration and loopback checks.
# Administrative operations are covered with fakes by setup/StreamioSetup.Tests.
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
    Test-Batch 'streamio-setup.exe --version' 0 "^streamio-setup $([regex]::Escape($Version))\s*\z"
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
} finally {
    Set-Location -LiteralPath $original.Path
    $env:RUN_CONSOLE_NO_PAUSE = $oldPause
    $env:STREAMIO_NO_PAUSE = $oldBatch
}
$global:LASTEXITCODE = 0
