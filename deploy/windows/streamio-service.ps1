# Windows PowerShell 5.1. Called by the .cmd entry points with delayed expansion off.
param([string]$Operation)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$nssm = Join-Path $root 'nssm.exe'
$system = Join-Path $env:SystemRoot 'System32'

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

function Get-RoleStatus {
    try { (Get-Service -Name $name -ErrorAction Stop).Status.ToString() }
    catch {
        if ($_.FullyQualifiedErrorId -like 'NoServiceFoundForGivenName*') { return 'Missing' }
        throw
    }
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
    if ($role -eq 'manager') {
        $name = 'StreamioSessionManager'
        $display = 'Streamio Session Manager'
        $exe = Join-Path $root 'streamio-session-manager.exe'
        $port = Confirm-Port $env:SESSION_MANAGER_PORT
        $env:BACKEND_PATH = Join-Path $root 'streamio.exe'
        $healthPath = '/api/sessions'
        $expectedStatus = 401
    } elseif ($role -eq 'gateway') {
        $name = 'StreamioGateway'
        $display = 'Streamio Gateway'
        $exe = Join-Path $root 'streamio-gateway.exe'
        $port = Confirm-Port $env:GATEWAY_PORT
        $healthPath = '/healthz'
        $expectedStatus = 200
    } else {
        if ($action -ne 'console') { throw 'Local desktop mode is console-only.' }
        $exe = Join-Path $root 'streamio.exe'
        $port = Confirm-Port $env:STREAMIO_LOCAL_PORT
    }
    $data = Join-Path $env:STREAMIO_DATA $role
    $config = Join-Path $data 'service.env'
    $logs = Join-Path $data 'logs'
    $env:STREAMIO_CONFIG_FILE = $config
    if ($action -eq 'init') { Assert-Administrator; Initialize-Role; exit 0 }
    if ($action -eq 'status') { Write-Host "$name - $(Get-RoleStatus) - TCP $port - $logs"; exit 0 }
    if ($action -eq 'logs') {
        foreach ($log in 'service-stderr.log','service-stdout.log') {
            Write-Host "$logs\$log"
            if (Test-Path -LiteralPath "$logs\$log") { Get-Content -LiteralPath "$logs\$log" -Tail 60 }
        }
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
