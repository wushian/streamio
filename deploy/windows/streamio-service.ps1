# Windows PowerShell 5.1. Called by the .cmd entry points with delayed expansion off.
param([string]$Operation)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$nssm = Join-Path $root 'nssm.exe'
$system = Join-Path $env:SystemRoot 'System32'
. (Join-Path $root 'streamio-config.ps1')

function Assert-Administrator {
    $user = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$user.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Please re-run this command as Administrator.'
    }
}

function Confirm-Port([string]$Value) {
    if ($Value -notmatch '^[1-9][0-9]{0,4}$' -or [int]$Value -gt 65535) {
        throw 'Invalid port. Use a decimal TCP port from 1 to 65535.'
    }
    [int]$Value
}

function Get-ListenerOwners([int]$Port) {
    # Match local TCP port and a zero remote port in both address families.
    $rows = & "$system\netstat.exe" -ano
    if ($LASTEXITCODE) { throw 'Unable to inspect TCP listeners.' }
    $owners = foreach ($row in $rows) {
        if ($row -match "^\s*TCP\s+\S+:$Port\s+\S+:0\s+\S+\s+(\d+)\s*$") { [int]$Matches[1] }
    }
    $owners | Sort-Object -Unique
}

function Assert-PortFree([int]$Port) {
    $owners = @(Get-ListenerOwners $Port)
    if ($owners.Count) {
        foreach ($id in $owners) {
            $process = Get-Process -Id $id -ErrorAction SilentlyContinue
            Write-Host "TCP $Port is in use by PID $id $($process.ProcessName)"
        }
        throw 'Not starting. Free the port or change service-config.cmd and reinstall.'
    }
}

function Set-FirewallRule($Name, $Ports, $Remote, $Program) {
    $tool = "$system\netsh.exe"
    & $tool advfirewall firewall show rule "name=$Name" | Out-Null
    if ($LASTEXITCODE -eq 0) {
        & $tool advfirewall firewall delete rule "name=$Name" dir=in | Out-Null
        if ($LASTEXITCODE) { throw "Failed to remove $Name" }
    } elseif ($LASTEXITCODE -ne 1) { throw "Failed to inspect $Name" }
    if (!$Ports) { Write-Host "Removed rule if present - $Name"; return }
    $options = @("name=$Name",'dir=in','action=allow','protocol=TCP',"localport=$Ports",
        "remoteip=$Remote",'profile=domain,private','enable=yes')
    if ($Program) { $options += "program=$Program" }
    & $tool advfirewall firewall add rule @options
    if ($LASTEXITCODE) { throw "Failed to add $Name" }
    Write-Host "$Name allows TCP $Ports from $Remote on Domain and Private profiles."
}

function Update-Firewall([string]$Role, [string]$Remote, [string]$Port, [bool]$Remove) {
    if ($Role -notin 'manager','gateway') { throw 'Expected gateway or manager.' }
    if (!$Remove) {
        # Validate every input before elevation or changing any existing rules.
        $Port = Confirm-Port $Port
        if ($Role -eq 'gateway' -and ($Port -eq $env:SESSION_MANAGER_PORT -or
            ([int]$Port -ge 9001 -and [int]$Port -le 9999))) {
            throw 'Invalid gateway port. The manager and desktop TCP ports are private.'
        }
        if ($Role -eq 'manager' -or $Remote -ne 'LocalSubnet') {
            $parts = $Remote.Split('/')
            $ip = $null
            if ($parts.Count -gt 2 -or ![IPAddress]::TryParse($parts[0], [ref]$ip) -or
                $ip.AddressFamily -ne 'InterNetwork' -or $ip.ToString() -ne $parts[0] -or
                $ip.Equals([IPAddress]::Any) -or $ip.Equals([IPAddress]::Broadcast) -or
                ($parts.Count -eq 2 -and ($Role -eq 'manager' -or $parts[1] -notmatch '^([1-9]|[12][0-9]|3[0-2])$'))) {
                throw 'Specify a gateway IPv4 address for manager or a client IPv4 address/subnet for gateway.'
            }
        }
        if ($Role -eq 'manager' -and !(Test-Path -LiteralPath "$root\streamio.exe" -PathType Leaf)) {
            throw 'Missing streamio.exe beside the scripts.'
        }
    }
    Assert-Administrator
    if ($Role -eq 'gateway') {
        Set-FirewallRule 'Streamio Gateway TCP' $Port $Remote
    } else {
        # Only this binary can receive connections on dynamically allocated session ports.
        $range = if (!$Remove) { '9001-9999' }
        Set-FirewallRule 'Streamio Session Manager TCP' $Port $Remote
        Set-FirewallRule 'Streamio Managed Desktops TCP' $range $Remote "$root\streamio.exe"
    }
}

function Get-ServiceState([string]$ServiceName) {
    try { $service = Get-Service -Name $ServiceName -ErrorAction Stop }
    catch {
        if ($_.FullyQualifiedErrorId -like 'NoServiceFoundForGivenName*') { return 'Missing' }
        throw
    }
    $status = $service.Status.ToString()
    if ($status -eq 'Stopped' -and $service.StartType -eq 'Disabled') { return 'Disabled' }
    $status
}

function Get-RoleStatus {
    $status = Get-ServiceState $name
    if ($status -eq 'Disabled') { 'Stopped' } else { $status }
}

function Assert-OwnedService {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
    $app = Get-ItemPropertyValue -LiteralPath "$key\Parameters" -Name Application
    $wrapper = Get-ItemPropertyValue -LiteralPath $key -Name ImagePath
    if ($app.Trim('"') -ne $exe -or $wrapper.Trim('"') -ne $nssm) {
        throw "Refusing to change $name from a different installation."
    }
}

function Invoke-Nssm {
    & $nssm @args | Out-Null
    if ($LASTEXITCODE) { throw "NSSM $($args[0]) $($args[2]) failed with exit code $LASTEXITCODE." }
}

function Remove-RoleService {
    if ((Get-RoleStatus) -eq 'Missing') { return }
    Assert-OwnedService
    if ((Get-RoleStatus) -ne 'Stopped') { Invoke-Nssm stop $name }
    Start-Sleep -Seconds 3
    Invoke-Nssm remove $name confirm
    for ($i = 0; $i -lt 10; $i++) {
        Start-Sleep -Seconds 1
        if ((Get-RoleStatus) -eq 'Missing') { return }
    }
    throw "Close services.msc and retry. $name is still marked for deletion."
}

function Assert-PrivatePath($Path, [switch]$NewDirectory) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing link at $Path" }
    $acl = Get-Acl -LiteralPath $Path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    $current = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    if ($owner -notin 'S-1-5-18','S-1-5-32-544',$current) {
        throw "Expected an administrator-owned location at $Path"
    }
    if ($NewDirectory) { return }
    # A LocalSystem service must never start from a user-writable location.
    $write = [Security.AccessControl.FileSystemRights]'Write,Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership'
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and
            $rule.IdentityReference.Value -in 'S-1-1-0','S-1-5-4','S-1-5-11','S-1-5-32-545' -and
            ($rule.FileSystemRights -band $write)) {
            throw "Untrusted users have write access to $Path. Use a dedicated administrator-owned directory."
        }
    }
}

function Set-RoleAccess($Path, $Account, $Rights, [switch]$NewDirectory) {
    Assert-PrivatePath $Path -NewDirectory:$NewDirectory
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($entry in @($acl.Access)) { $acl.RemoveAccessRuleSpecific($entry) }
    $inherit = if (Test-Path -LiteralPath $Path -PathType Container) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    foreach ($id in 'S-1-5-18','S-1-5-32-544') {
        $sid = [Security.Principal.SecurityIdentifier]::new($id)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl',$inherit,'None','Allow'))
    }
    if ($Account) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Account,$Rights,$inherit,'None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Initialize-Role {
    # Only the two fixed role subdirectories are managed. Never replace a site file.
    foreach ($folder in $env:STREAMIO_DATA,$data) {
        if (!(Test-Path -LiteralPath $folder)) {
            New-Item -ItemType Directory -Path $folder | Out-Null
            # New ProgramData subdirectories may inherit create-file rights for ordinary users.
            Set-RoleAccess $folder -NewDirectory
        }
        Assert-PrivatePath $folder
    }
    if (Test-Path -LiteralPath $config) { Write-Host "Keeping $config"; return }
    Set-RoleAccess $data
    $content = Get-Content -LiteralPath "$root\$role.env.example" -Raw -Encoding UTF8
    $content = $content.Replace('127.0.0.1:8080',"127.0.0.1:$($env:GATEWAY_PORT)")
    $content = $content.Replace('127.0.0.1:9100',"127.0.0.1:$($env:SESSION_MANAGER_PORT)")
    $content = $content.Replace('HOST_ID=',"HOST_ID=$([guid]::NewGuid())")
    [IO.File]::WriteAllText($config, $content, [Text.UTF8Encoding]::new($false))
    Write-Host "Fill in $config then run install-service.cmd $role"
}

function Confirm-Configuration {
    if (!(Test-Path -LiteralPath $config -PathType Leaf)) {
        throw "Missing $config. Run service-control.cmd init $role and fill in the site settings."
    }
    & $exe --check-config
    if ($LASTEXITCODE) { throw 'Configuration check failed. The service was not changed.' }
}

function Get-RoleEnvironment {
    "STREAMIO_CONFIG_FILE=$config"
    if ($role -eq 'manager') {
        "SESSION_MANAGER_PORT=$port"
        "BACKEND_PATH=$($env:BACKEND_PATH)"
    } else {
        "GATEWAY_PORT=$port"
    }
}

function Assert-InstalledSettings {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name\Parameters"
    $installed = Get-ItemPropertyValue -LiteralPath $key -Name AppEnvironmentExtra
    if (Compare-Object @(Get-RoleEnvironment) @($installed)) {
        throw "Service settings changed. Run install-service.cmd $role to apply them."
    }
}

function Install-RoleService {
    Assert-PrivatePath $root
    foreach ($path in $exe,$nssm,$env:STREAMIO_DATA,$data,$config) { Assert-PrivatePath $path }
    if ($role -eq 'manager') { Assert-PrivatePath $env:BACKEND_PATH }
    Confirm-Configuration
    if (!(Test-Path -LiteralPath $logs)) { New-Item -ItemType Directory -Path $logs | Out-Null }
    Assert-PrivatePath $logs
    Remove-RoleService
    Invoke-Nssm install $name $exe
    Invoke-Nssm set $name Start SERVICE_DEMAND_START
    # Give the gateway a dedicated virtual account. Only the WTS manager needs LocalSystem.
    $account = $null
    if ($role -eq 'gateway') {
        $account = "NT SERVICE\$name"
        & "$system\sc.exe" config $name 'obj=' $account | Out-Null
        if ($LASTEXITCODE) { throw 'Could not assign the gateway virtual account.' }
    }
    Set-RoleAccess $data $account ReadAndExecute
    Set-RoleAccess $config $account Read
    Set-RoleAccess $logs $account Modify
    $settings = [ordered]@{
        Application = $exe
        AppDirectory = $root
        DisplayName = $display
        Description = "Streamio ($role) - $display"
        AppStdout = "$logs\service-stdout.log"
        AppStderr = "$logs\service-stderr.log"
        AppRotateFiles = 1
        AppRotateOnline = 1
        AppRotateSeconds = 86400
        AppRotateBytes = 10485760
        AppStopMethodConsole = 15000
        AppStopMethodWindow = 5000
        AppStopMethodThreads = 5000
        AppRestartDelay = 5000
        AppThrottle = 10000
    }
    foreach ($pair in $settings.GetEnumerator()) {
        Invoke-Nssm set $name $pair.Key $pair.Value
    }
    Invoke-Nssm set $name AppExit Default Restart
    $options = @(Get-RoleEnvironment)
    Invoke-Nssm set $name AppEnvironmentExtra @options
    Invoke-Nssm set $name Start SERVICE_DELAYED_AUTO_START
    Write-Host "Installed $name. Logs in $logs"
}

function Test-LocalEndpoint {
    $request = [Net.HttpWebRequest]::Create("http://127.0.0.1:$port$healthPath")
    $request.Proxy = $null
    $request.Timeout = 2000
    $request.AllowAutoRedirect = $false
    try { $response = $request.GetResponse() }
    catch [Net.WebException] { $response = $_.Exception.Response }
    if (!$response) { return $false }
    try { [int]$response.StatusCode -eq $expectedStatus } finally { $response.Dispose() }
}

function Start-RoleService {
    if ((Get-RoleStatus) -ne 'Running') {
        Assert-PortFree $port
        Invoke-Nssm start $name
    }
    Confirm-RoleHealth
}

function Confirm-RoleHealth {
    # Require a stable child of this NSSM instance and an application response.
    Start-Sleep -Seconds 6
    $last = 0
    for ($i = 0; $i -lt 20; $i++) {
        $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
        $owners = @(Get-ListenerOwners $port)
        if ($service.State -eq 'Running' -and $owners.Count -eq 1) {
            $child = Get-CimInstance Win32_Process -Filter "ProcessId=$($owners[0])"
            if ($child.ExecutablePath -eq $exe -and $child.ParentProcessId -eq $service.ProcessId -and (Test-LocalEndpoint)) {
                if ($last -eq $child.ProcessId) {
                    Write-Host "$name running, PID $last, http://127.0.0.1:$port$healthPath HTTP $expectedStatus"
                    return
                }
                $last = $child.ProcessId
            } else { $last = 0 }
        } else { $last = 0 }
        Start-Sleep -Seconds 2
    }
    throw "$name is not healthy on TCP $port. Check $logs\service-stderr.log and service-stdout.log."
}

function Set-RoleContext([string]$Role) {
    # The other functions read these script variables. A plain assignment here would stay local.
    $script:role = $Role
    if ($role -eq 'manager') {
        $script:name = 'StreamioSessionManager'
        $script:display = 'Streamio Session Manager'
        $script:exe = Join-Path $root 'streamio-session-manager.exe'
        $script:port = Confirm-Port $env:SESSION_MANAGER_PORT
        $env:BACKEND_PATH = Join-Path $root 'streamio.exe'
        $script:healthPath = '/api/sessions'
        $script:expectedStatus = 401
    } elseif ($role -eq 'gateway') {
        $script:name = 'StreamioGateway'
        $script:display = 'Streamio Gateway'
        $script:exe = Join-Path $root 'streamio-gateway.exe'
        $script:port = Confirm-Port $env:GATEWAY_PORT
        $script:healthPath = '/healthz'
        $script:expectedStatus = 200
    } else {
        if ($action -ne 'console') { throw 'Local desktop mode is console-only.' }
        $script:exe = Join-Path $root 'streamio.exe'
        $script:port = Confirm-Port $env:STREAMIO_LOCAL_PORT
    }
    $script:data = Join-Path $env:STREAMIO_DATA $role
    $script:config = Join-Path $data 'service.env'
    $script:logs = Join-Path $data 'logs'
    $env:STREAMIO_CONFIG_FILE = $config
}

function Show-RoleLogs([int]$Tail = 60) {
    foreach ($log in 'service-stderr.log','service-stdout.log') {
        Write-Host "$logs\$log"
        if (Test-Path -LiteralPath "$logs\$log") { Get-Content -LiteralPath "$logs\$log" -Tail $Tail }
    }
}

function Get-RequestedRoles($Values) {
    $usage = 'Usage: start-streamio.cmd [check [json]] [gateway] [manager]'
    $names = @($Values)
    if (!$names.Count -and $env:STREAMIO_ROLES) {
        $names = @($env:STREAMIO_ROLES.Split(' ', [StringSplitOptions]::RemoveEmptyEntries))
        $usage += '. Check STREAMIO_ROLES in service-config.cmd.'
    }
    if (!$names.Count) { $names = 'gateway','manager' }
    if (@($names | Where-Object { $_ -notin 'gateway','manager' }).Count -or
        @($names | Sort-Object -Unique).Count -ne $names.Count) { throw $usage }
    'gateway','manager' | Where-Object { $_ -in $names }
}

# Readiness checks never throw and never change anything. Their text must not contain a setting value.
function New-Check([string]$Id, [string]$State, [string]$Text) {
    [pscustomobject]@{ Id = $Id; State = $State; Text = ($Text -replace '\s+', ' ').Trim() }
}

function Test-InstallPath {
    try { Assert-PrivatePath $root; New-Check 'install-path' 'ok' $root }
    catch { New-Check 'install-path' 'fail' $_.Exception.Message }
}

function Test-NssmFile {
    if (!(Test-Path -LiteralPath $nssm -PathType Leaf)) {
        return New-Check 'nssm' 'fail' 'Missing nssm.exe. start-streamio.cmd downloads it.'
    }
    try { & "$root\get-nssm.ps1" 6>$null | Out-Null; New-Check 'nssm' 'ok' 'Verified nssm.exe' }
    catch { New-Check 'nssm' 'fail' $_.Exception.Message }
}

function Get-DependencyServiceNames {
    $names = "$env:STREAMIO_DEPENDENCY_SERVICES".Trim()
    if (!(Test-ServiceConfigValue 'STREAMIO_DEPENDENCY_SERVICES' $names)) {
        throw 'Invalid STREAMIO_DEPENDENCY_SERVICES in service-config.cmd. Use service names separated by one space.'
    }
    $names.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
}

function Test-DependencyServices {
    try {
        foreach ($item in @(Get-DependencyServiceNames)) {
            $state = Get-ServiceState $item
            New-Check 'dependency-service' $(if ($state -eq 'Running') { 'ok' } else { 'fail' }) "$item is $state"
        }
    } catch { New-Check 'dependency-service' 'fail' $_.Exception.Message }
}

function Test-SharedSecret {
    # Only meaningful when both roles are configured on this host.
    try {
        $secrets = @(foreach ($item in 'gateway','manager') {
            Get-EnvValue (Read-EnvDocument "$env:STREAMIO_DATA\$item\service.env") 'VDI_SECRET'
        })
    } catch { return }
    if ($secrets.Count -ne 2 -or !$secrets[0] -or !$secrets[1]) { return }
    if ([string]::Equals($secrets[0], $secrets[1], [StringComparison]::Ordinal)) {
        New-Check 'vdi-secret' 'ok' 'Gateway and manager use the same VDI_SECRET'
    } else { New-Check 'vdi-secret' 'fail' 'Gateway and manager have different VDI_SECRET settings' }
}

function Test-RoleFiles {
    $files = @($exe)
    if ($role -eq 'manager') { $files += $env:BACKEND_PATH }
    $missing = @($files | Where-Object { !(Test-Path -LiteralPath $_ -PathType Leaf) })
    if ($missing.Count) { New-Check 'files' 'fail' "Missing $($missing -join ', ')" }
    else { New-Check 'files' 'ok' ($files -join ', ') }
}

function Test-RoleRuntime {
    if ($role -ne 'manager') { return }
    # Same lookup as session-manager/src/windows_process.rs.
    $gst = $env:GSTREAMER_1_0_ROOT_MSVC_X86_64
    if (!$gst) { $gst = 'C:\gstreamer\1.0\msvc_x86_64' }
    if (Test-Path -LiteralPath "$root\lib\gstreamer-1.0" -PathType Container) {
        New-Check 'runtime' 'ok' 'Bundled GStreamer runtime'
    } elseif (Test-Path -LiteralPath "$gst\bin\gstreamer-1.0-0.dll" -PathType Leaf) {
        New-Check 'runtime' 'ok' "GStreamer runtime in $gst"
    } else { New-Check 'runtime' 'fail' "Missing GStreamer runtime in $root\lib\gstreamer-1.0 and $gst" }
}

function Test-RoleConfiguration {
    if (!(Test-Path -LiteralPath $config -PathType Leaf)) {
        return New-Check 'config' 'fail' "Missing $config. Run service-control.cmd init $role."
    }
    try {
        $result = Invoke-ConfigCheck $exe $config
        New-Check 'config' $(if ($result.ExitCode) { 'fail' } else { 'ok' }) "$config - $($result.Message)"
    } catch { New-Check 'config' 'fail' $_.Exception.Message }
}

function Test-TcpEndpoint([string]$HostName, [int]$Port) {
    try { $addresses = [Net.Dns]::GetHostAddresses($HostName) } catch { return $false }
    foreach ($address in $addresses) {
        $client = [Net.Sockets.TcpClient]::new($address.AddressFamily)
        try { if ($client.ConnectAsync($address, $Port).Wait(3000)) { return $true } }
        catch { continue }
        finally { $client.Dispose() }
    }
    $false
}

function Test-RoleDependencies {
    # Assign the single row directly. PowerShell flattens it when it is the output of an if block.
    $targets = , @('GATEWAY_URL','Gateway',80,'warn')
    if ($role -eq 'gateway') {
        $targets = @('DATABASE_URL','PostgreSQL',5432,'fail'), @('REDIS_URL','Redis',6379,'fail'), @('OIDC_ISSUER_URL','OIDC issuer',443,'warn')
    }
    # A missing or unreadable file is already reported by the config check.
    try { $document = Read-EnvDocument $config } catch { return }
    foreach ($target in $targets) {
        $key, $label, $defaultPort, $severity = $target
        $value = Get-EnvValue $document $key
        if (!$value) { continue }
        $uri = $null
        # The PostgreSQL client also accepts the server in the query string. Do not guess in that case.
        if (![Uri]::TryCreate($value, [UriKind]::Absolute, [ref]$uri) -or !$uri.DnsSafeHost -or
            $uri.Query -match '[?&](host|hostaddr|port)=') {
            New-Check 'dependency' 'warn' "$label was not checked. No single host in $key"
            continue
        }
        $number = if ($uri.Port -gt 0) { $uri.Port } else { $defaultPort }
        $server = $uri.DnsSafeHost
        $address = $null
        # .NET Framework expands IPv6 addresses. Show the short form.
        if ($server.Contains(':') -and [Net.IPAddress]::TryParse($server, [ref]$address)) { $server = "$address" }
        $shown = if ($address) { "[$server]:$number" } else { "${server}:$number" }
        if (Test-TcpEndpoint $server $number) { New-Check 'dependency' 'ok' "$label $shown is reachable" }
        else { New-Check 'dependency' $severity "$label $shown is not reachable ($key)" }
    }
}

function Test-RoleFirewall {
    $rules = if ($role -eq 'gateway') { @('Streamio Gateway TCP') } else { 'Streamio Session Manager TCP','Streamio Managed Desktops TCP' }
    $hint = if ($role -eq 'gateway') { 'add-firewall-rule.cmd' } else { 'add-firewall-rule.cmd manager <gateway-ip>' }
    try {
        $missing = @(foreach ($rule in $rules) {
            & "$system\netsh.exe" advfirewall firewall show rule "name=$rule" | Out-Null
            if ($LASTEXITCODE) { $rule }
        })
        if ($missing.Count) { New-Check 'firewall' 'warn' "No rule $($missing -join ', '). For remote clients run $hint" }
        else { New-Check 'firewall' 'ok' ($rules -join ', ') }
    } catch { New-Check 'firewall' 'warn' $_.Exception.Message }
}

function Test-RoleService {
    try {
        $state = Get-RoleStatus
        New-Check 'service' $(if ($state -eq 'Running') { 'ok' } else { 'fail' }) "$name is $state"
    } catch { New-Check 'service' 'fail' $_.Exception.Message; return }
    if ($state -eq 'Missing') { return }
    try {
        Assert-OwnedService
        Assert-InstalledSettings
        New-Check 'settings' 'ok' 'Installed settings match service-config.cmd'
    } catch { New-Check 'settings' 'fail' $_.Exception.Message }
    if ($state -ne 'Running') { return }
    $url = "http://127.0.0.1:$port$healthPath"
    try { $healthy = Test-LocalEndpoint } catch { $healthy = $false }
    if ($healthy) { New-Check 'health' 'ok' "$url HTTP $expectedStatus" }
    else { New-Check 'health' 'fail' "$url did not return HTTP $expectedStatus" }
}

function Get-ReadinessReport($Roles) {
    $settings = [ordered]@{}
    foreach ($key in Get-ServiceConfigKeys) { $settings[$key] = "$([Environment]::GetEnvironmentVariable($key))" }
    $shared = @(Test-InstallPath; Test-NssmFile; Test-DependencyServices; Test-SharedSecret)
    $entries = @(foreach ($item in $Roles) {
        Set-RoleContext $item
        $checks = @(Test-RoleFiles; Test-RoleRuntime; Test-RoleConfiguration; Test-RoleDependencies; Test-RoleService; Test-RoleFirewall)
        $status = try { Get-RoleStatus } catch { 'Unknown' }
        [ordered]@{ role = $item; service = $name; status = $status; port = $port; config = $config; logs = $logs; checks = $checks }
    })
    [ordered]@{ version = 1; root = $root; settings = $settings; checks = $shared; roles = $entries }
}

function ConvertTo-AsciiJson($Value) {
    # The code page of redirected output varies, so escape everything outside ASCII.
    $text = ConvertTo-Json -InputObject $Value -Compress -Depth 6
    [regex]::Replace($text, '[^\x00-\x7F]', { param($match) '\u{0:x4}' -f [int][char]$match.Value })
}

function Start-DependencyServices {
    # Start only what the administrator listed. Never change a startup type.
    foreach ($item in @(Get-DependencyServiceNames)) {
        $state = Get-ServiceState $item
        if ($state -eq 'Running') { continue }
        if ($state -in 'Missing','Disabled') {
            throw "Dependency service $item is $state. Install or enable it, or correct STREAMIO_DEPENDENCY_SERVICES."
        }
        Write-Host "Starting $item"
        if ($state -eq 'Stopped') {
            & "$system\sc.exe" start $item | Out-Null
            if ($LASTEXITCODE) { throw "Could not start dependency service $item (exit code $LASTEXITCODE)." }
        }
        for ($i = 0; $i -lt 30 -and (Get-ServiceState $item) -ne 'Running'; $i++) { Start-Sleep -Seconds 1 }
        if ((Get-ServiceState $item) -ne 'Running') { throw "Dependency service $item did not reach Running in 30 seconds." }
    }
}

function Sync-RoleService {
    $state = Get-RoleStatus
    if ($state -in 'Missing','Stopped') { Assert-PortFree $port }
    if ($state -eq 'Missing') { Install-RoleService; Start-RoleService; return }
    Assert-OwnedService
    $drift = $false
    try { Assert-InstalledSettings } catch { $drift = $true }
    if ($drift) { Install-RoleService; Start-RoleService; return }
    if ($state -eq 'Running') {
        try { Confirm-RoleHealth; Write-Host "$name already running"; return }
        catch { Write-Host "$name is running but not healthy. Restarting once." }
    }
    if ((Get-RoleStatus) -ne 'Stopped') { Invoke-Nssm stop $name }
    Start-RoleService
}

try {
    Set-Location -LiteralPath $root
    $role = 'gateway'
    $action = $Operation
    $params = @($args)
    if ($Operation -eq 'control') {
        $action = 'status'
        if ($params.Count) {
            $action = $params[0]
            $params = @($params | Select-Object -Skip 1)
        }
        if ($action -notin 'status','logs','start','stop','restart','init','check') {
            throw 'Usage: service-control.cmd status|logs|start|stop|restart|init|check [gateway|manager]'
        }
    }
    if ($action -in 'up','elevate') {
        $check = $params.Count -and $params[0] -eq 'check'
        if ($check) { $params = @($params | Select-Object -Skip 1) }
        $json = $check -and $params.Count -and $params[0] -eq 'json'
        if ($json) { $params = @($params | Select-Object -Skip 1) }
        # Reject bad arguments before elevation or any change.
        $roles = @(Get-RequestedRoles $params)
        if ($action -eq 'elevate') {
            # Pass only these fixed words to the elevated process.
            $tokens = @()
            if ($check) { $tokens += 'check' }
            if ($json) { $tokens += 'json' }
            $tokens += $roles
            $line = '/d /c ""{0}" {1}"' -f (Join-Path $root 'start-streamio.cmd'), ($tokens -join ' ')
            $child = Start-Process -FilePath "$system\cmd.exe" -ArgumentList $line -Verb RunAs -PassThru
            $child.WaitForExit()
            exit $child.ExitCode
        }
        Assert-Administrator
        if ($check) {
            $report = Get-ReadinessReport $roles
            $failed = 0
            foreach ($scope in @(@{ role = 'host'; checks = $report.checks }) + $report.roles) {
                foreach ($entry in $scope.checks) {
                    Write-Host "[$($entry.State)] $($scope.role) $($entry.Id) - $($entry.Text)"
                    if ($entry.State -eq 'fail') { $failed++ }
                }
            }
            if ($json) { [Console]::Out.WriteLine('STREAMIO-REPORT ' + (ConvertTo-AsciiJson $report)) }
            exit [int]($failed -gt 0)
        }
        & "$root\get-nssm.ps1"
        $pending = @()
        foreach ($item in $roles) {
            Set-RoleContext $item
            foreach ($entry in @(Test-InstallPath; Test-RoleFiles; Test-RoleRuntime)) {
                if ($entry.State -eq 'fail') { throw $entry.Text }
            }
            if (!(Test-Path -LiteralPath $config -PathType Leaf)) { Initialize-Role; $pending += $config; continue }
            try { Confirm-Configuration } catch { Write-Host $_.Exception.Message; $pending += $config }
        }
        if ($pending.Count) {
            Write-Host '[ACTION REQUIRED] Edit these files (streamio-ui.cmd or an elevated editor), then run start-streamio.cmd again:'
            $pending | ForEach-Object { Write-Host "  $_" }
            exit 2
        }
        Start-DependencyServices
        foreach ($item in $roles) {
            Set-RoleContext $item
            foreach ($entry in @(Test-RoleDependencies)) {
                if ($entry.State -eq 'fail') { throw $entry.Text }
                if ($entry.State -eq 'warn') { Write-Host "[warn] $($entry.Text)" }
            }
            try { Sync-RoleService } catch { Show-RoleLogs 20; throw }
        }
        foreach ($item in $roles) {
            Set-RoleContext $item
            Write-Host "$name - $(Get-RoleStatus) - TCP $port - $logs"
            $entry = Test-RoleFirewall
            Write-Host "[$($entry.State)] firewall - $($entry.Text)"
        }
        Write-Host 'A running service keeps its old settings after service.env changes. Apply them with service-control.cmd restart gateway|manager.'
        exit 0
    }
    if ($params.Count -and $params[0] -in 'gateway','manager','local') {
        $role = $params[0].ToLowerInvariant()
        $params = @($params | Select-Object -Skip 1)
    }
    if ($action -eq 'firewall') {
        if ($params.Count -gt 2) { throw 'Usage: add-firewall-rule.cmd [port] [clients] or manager gateway-ip [port]' }
        if ($role -eq 'manager') {
            $remote = $params[0]
            $listen = if ($params.Count -gt 1) { $params[1] } else { $env:SESSION_MANAGER_PORT }
        } else {
            $listen = if ($params.Count) { $params[0] } else { $env:GATEWAY_PORT }
            $remote = if ($params.Count -gt 1) { $params[1] } else { $env:STREAMIO_CLIENTS }
        }
        Update-Firewall $role $remote $listen $false
        exit 0
    }
    if ($action -ne 'console' -and $params.Count) { throw 'Choose gateway or manager.' }
    if ($action -eq 'unfirewall') { Update-Firewall $role '' '' $true; exit 0 }
    Set-RoleContext $role
    if ($action -eq 'init') { Assert-Administrator; Initialize-Role; exit 0 }
    if ($action -eq 'status') { Write-Host "$name - $(Get-RoleStatus) - TCP $port - $logs"; exit 0 }
    if ($action -eq 'logs') {
        Show-RoleLogs
        exit 0
    }
    if ($action -eq 'console') {
        if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing $exe" }
        if ($params[0] -ne '--version') {
            if ($role -eq 'local') {
                if ($env:OWNER_SUB -or $env:SESSION_ID -or $env:BACKEND_TOKEN_SECRET -or
                    (Get-Service -Name StreamioSessionManager -ErrorAction SilentlyContinue)) {
                    throw 'Refusing local development mode in a managed environment.'
                }
                $env:STREAMIO_DEV_NO_AUTH = '1'
                $env:PORT = "$port"
                Write-Host 'Local development only. Unauthenticated loopback access.'
            } else {
                $state = Get-RoleStatus
                if ($state -notin 'Stopped','Missing') { throw "$name is not stopped ($state)." }
                Confirm-Configuration
            }
            Assert-PortFree $port
            Write-Host "Foreground as $([Security.Principal.WindowsIdentity]::GetCurrent().Name) - http://127.0.0.1:$port/ - Ctrl+C to stop"
        }
        & $exe @params
        $code = $LASTEXITCODE
        Write-Host "Application exited with code $code"
        exit $code
    }
    if ($action -eq 'check') { Confirm-Configuration; exit 0 }
    Assert-Administrator
    if (!(Test-Path -LiteralPath $nssm -PathType Leaf)) { throw 'Missing nssm.exe. Run get-nssm.cmd first.' }
    & "$root\get-nssm.ps1"
    if ($action -eq 'uninstall') {
        Remove-RoleService
        Update-Firewall $role '' '' $true
        Write-Host "Removed $name. Kept application, settings and logs."
    } elseif ($action -eq 'install') {
        Install-RoleService
        Start-RoleService
    } elseif ($action -in 'start','stop','restart') {
        Assert-OwnedService
        if ($action -ne 'stop') {
            Confirm-Configuration
            Assert-InstalledSettings
        }
        if ($action -ne 'start' -and (Get-RoleStatus) -ne 'Stopped') { Invoke-Nssm stop $name }
        if ($action -ne 'stop') { Start-RoleService }
    } else { throw 'Unsupported operation.' }
} catch {
    Write-Host "[ERROR] $($_.Exception.Message)"
    exit 1
}
