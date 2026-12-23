# Run this only on a fresh extraction created by package-windows.ps1. Administrator rights are not needed.
# The same checks run in Windows PowerShell 5.1 and PowerShell 7, only on files in a new temporary directory.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Directory = (Resolve-Path -LiteralPath $Directory).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "streamio-config-test-$([guid]::NewGuid())"
New-Item -ItemType Directory -Path $work | Out-Null

$driver = @'
param([string]$Directory, [string]$Work)
$ErrorActionPreference = 'Stop'
$script:group = 'startup'
function Assert($Condition, [string]$Text) { if (!$Condition) { throw $Text } }
function Assert-Throws([scriptblock]$Block, [string]$Pattern, [string]$Text) {
    $message = $null
    try { & $Block | Out-Null } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "$Text did not fail" }
    if ($message -notmatch $Pattern) { throw "$Text failed with an unexpected message. $message" }
}
function Get-Bytes([string]$Path) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) }
function Write-Text([string]$Path, [string]$Text, [bool]$Bom) {
    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($Bom))
}
function Start-Group([string]$Name) { $script:group = $Name; Write-Host "  $Name" }

try {
    $before = @(Get-ChildItem Env: | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join "`n"
    $printed = . (Join-Path $Directory 'streamio-config.ps1')
    Assert ($null -eq $printed) 'Loading the library produced output'
    $chinese = [string][char]0x4E2D + [char]0x6587
    $gateway = Join-Path $Directory 'streamio-gateway.exe'
    $manager = Join-Path $Directory 'streamio-session-manager.exe'
    $sid = 'S-1-5-21-1-2-3-1001'

    Start-Group 'untouched text'
    $sample = "# note $chinese`n`nVDI_SECRET=a=b`n  # indented`nHOST_LABEL=old`n`t`nMAX_SESSIONS=3`n"
    $file = Join-Path $Work 'sample.env'
    foreach ($bom in $false, $true) {
        foreach ($text in $sample, $sample.Replace("`n", "`r`n"), $sample.TrimEnd(), $sample.Replace("`n", "`r`n").TrimEnd(), "A=1`r`nB=2`nC=3`r`n", '') {
            Write-Text $file $text $bom
            $document = Read-EnvDocument $file
            Assert ($document.HasBom -eq $bom) 'BOM detection'
            Assert ([Convert]::ToBase64String((ConvertTo-EnvBytes $document)) -ceq (Get-Bytes $file)) 'Unchanged document differs'
            if ($text -notmatch 'HOST_LABEL') { continue }
            Set-EnvValue $document 'HOST_LABEL' 'new'
            $expected = [Text.UTF8Encoding]::new($bom)
            $expected = @($expected.GetPreamble()) + @($expected.GetBytes($text.Replace('HOST_LABEL=old', 'HOST_LABEL=new')))
            Assert ([Convert]::ToBase64String((ConvertTo-EnvBytes $document)) -ceq [Convert]::ToBase64String([byte[]]$expected)) 'More than one line changed'
        }
    }
    foreach ($case in @("A=1`r`n", "A=1`r`nB=2`r`n"), @("A=1`n", "A=1`nB=2`n"), @("X=0`nA=1", "X=0`nA=1`nB=2")) {
        Write-Text $file $case[0] $false
        $document = Read-EnvDocument $file
        Set-EnvValue $document 'B' '2'
        Assert ([Text.Encoding]::UTF8.GetString((ConvertTo-EnvBytes $document)) -ceq $case[1]) 'Appended setting'
    }
    Write-Text $file "# MAX_SESSIONS=1`r`nHOST_LABEL=x`r`nMAX_SESSIONS=3`r`n`r`n" $false
    $document = Read-EnvDocument $file
    Remove-EnvValue $document 'MAX_SESSIONS'
    Assert ([Text.Encoding]::UTF8.GetString((ConvertTo-EnvBytes $document)) -ceq "# MAX_SESSIONS=1`r`nHOST_LABEL=x`r`n`r`n") 'Removed setting'
    [IO.File]::WriteAllBytes($file, [byte[]](65, 61, 255, 10))
    Assert-Throws { Read-EnvDocument $file } 'not valid UTF-8' 'Invalid UTF-8'

    Start-Group 'format rules'
    foreach ($value in 'a=b=', '!x!', '%PATH%', 'a & b', '# no comment', 'two words', $chinese, '', '"quoted"', '$1 $& \') {
        Write-Text $file $sample $false
        $document = Read-EnvDocument $file
        Set-EnvValue $document 'HOST_LABEL' $value
        [IO.File]::WriteAllBytes($file, (ConvertTo-EnvBytes $document))
        Assert ((Get-EnvValue (Read-EnvDocument $file) 'HOST_LABEL') -ceq $value) 'Value round trip'
    }
    foreach ($code in 0, 10, 13) {
        Assert-Throws { Set-EnvValue $document 'HOST_LABEL' "a$([char]$code)b" } 'one line' "Character $code"
    }
    Assert-Throws { Set-EnvValue $document "HOST_LABEL`n" 'x' } 'Invalid setting name' 'Name with a line break'
    Write-Text $file "VDI_SECRET=hidden-one`nVDI_SECRET=hidden-two`nHOST_ID =x`nBOGUS=hidden-three`nhidden-four`nHOST_LABEL= x`nMAX_SESSIONS=1`rhidden-five`n" $false
    $problems = @(Get-EnvProblems (Read-EnvDocument $file) 'manager')
    Assert (($problems.Line -join ',') -ceq '2,3,4,5,6,7') "Problem lines were $($problems.Line -join ',')"
    Assert (($problems.Text -join ' ') -notmatch 'hidden|BOGUS') 'A problem text shows file content'
    Write-Text $file $sample $false
    Assert (@(Get-EnvProblems (Read-EnvDocument $file) 'manager').Count -eq 0) 'Clean file has problems'

    Start-Group 'agreement with the executables'
    $valid = @{
        gateway = @{
            JWT_SECRET = New-StreamioSecret; VDI_SECRET = New-StreamioSecret
            DATABASE_URL = 'postgres://user:hidden-pass@127.0.0.1/test'; REDIS_URL = 'redis://127.0.0.1/'
            GATEWAY_ORIGIN = 'https://gw.example.invalid'; OIDC_ISSUER_URL = 'https://id.example.invalid'
            OIDC_CLIENT_ID = 'test'; OIDC_CLIENT_SECRET = 'literal!%&=#test'
            OIDC_REDIRECT_URI = 'https://gw.example.invalid/auth/callback'; ADMIN_SUBS = 'one,two'
        }
        manager = @{
            VDI_SECRET = New-StreamioSecret; HOST_ID = "$([guid]::NewGuid())"; HOST_LABEL = "Desk $chinese"
            GATEWAY_URL = 'https://gw.example.invalid'; SESSION_MANAGER_URL = 'https://mgr.example.invalid'
            WINDOWS_USERS = "[{`"sub`":`"one`",`"sid`":`"$sid`"}]"; MAX_SESSIONS = '4'
        }
    }
    function New-Site([string]$Role) {
        # Every key in the layout table must be accepted, so the table cannot drift from the Rust rules.
        $path = Join-Path $Work "$Role.env"
        Copy-Item -LiteralPath (Join-Path $Directory "$Role.env.example") -Destination $path -Force
        $document = Read-EnvDocument $path
        $schema = @(Get-EnvSchema $Role)
        Assert (!(Compare-Object @($schema.Key) @($valid[$Role].Keys))) "$Role layout table and test values differ"
        foreach ($field in $schema) { Set-EnvValue $document $field.Key $valid[$Role][$field.Key] }
        $document
    }
    foreach ($role in 'gateway', 'manager') {
        $exe = if ($role -eq 'gateway') { $gateway } else { $manager }
        $document = New-Site $role
        $result = Test-EnvDocument $document $exe
        Assert ($result.ExitCode -eq 0) "Valid $role settings were rejected. $($result.Message)"
        Assert (@(Get-EnvProblems $document $role).Count -eq 0) "Valid $role settings have problems"
        foreach ($field in Get-EnvSchema $role) {
            Set-EnvValue $document $field.Key ''
            $result = Test-EnvDocument $document $exe
            # An empty optional number is invalid too, so only check the direction the table promises.
            if ($field.Required) {
                Assert ($result.ExitCode -ne 0) "$role accepted an empty $($field.Key)"
                Assert ($result.Message -match $field.Key) "$role did not name $($field.Key)"
            }
            foreach ($secret in 'JWT_SECRET', 'VDI_SECRET', 'OIDC_CLIENT_SECRET', 'DATABASE_URL') {
                $hidden = $valid[$role][$secret]
                Assert (!$hidden -or !$result.Message.Contains($hidden)) 'A validation message shows a secret'
            }
            Set-EnvValue $document $field.Key $valid[$role][$field.Key]
        }
        Assert (!(Test-Path -LiteralPath "$($document.Path).new")) 'A candidate file was left behind'
    }
    $document = New-Site 'gateway'
    foreach ($bad in @('VDI_SECRET', 'hidden-short'), @('DATABASE_URL', 'mysql://hidden-user@db/'), @('GATEWAY_ORIGIN', 'ftp://hidden-host/')) {
        Set-EnvValue $document $bad[0] $bad[1]
        $result = Test-EnvDocument $document $gateway
        Assert ($result.ExitCode -ne 0 -and $result.Message.Contains($bad[0]) -and $result.Message -notmatch 'hidden') "Bad $($bad[0]). $($result.Message)"
        Set-EnvValue $document $bad[0] $valid['gateway'][$bad[0]]
    }
    $env:STREAMIO_CONFIG_FILE = 'C:\previous'
    [void](Test-EnvDocument $document $gateway)
    Assert ($env:STREAMIO_CONFIG_FILE -ceq 'C:\previous') 'STREAMIO_CONFIG_FILE was not restored'
    $env:STREAMIO_CONFIG_FILE = $null
    Assert-Throws { Test-EnvDocument $document "$Work\missing.exe" } 'Missing' 'Missing executable'

    Start-Group 'saving and access rules'
    $document = New-Site 'gateway'
    $path = $document.Path
    # Only the parts that decide access count. BU, BA, SY and LS are well-known account aliases.
    $rules = '(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;LS)'
    $marked = $rules.Replace('(A;;', '(A;ID;')
    $plain = ConvertTo-AccessText "O:BAG:BAD:P$rules"
    Assert ($plain -ceq "D:P$rules") "Access text was $plain"
    foreach ($same in "O:BAG:SYD:P$rules", "O:SYG:BAD:PAI$rules", "O:BAG:BAD:PARAI$rules", "O:BAG:BAD:P${rules}S:AI",
        "O:BAG:BAD:P${rules}S:AI(AU;SAFA;FA;;;WD)", "O:BAG:BAD:PAI$marked", "O:BAG:BAD:P$rules(A;ID;FA;;;SY)") {
        Assert ((ConvertTo-AccessText $same) -ceq $plain) "Reported as a change $same"
    }
    foreach ($other in "D:$rules", "D:AI$rules", "D:P$rules(A;;FR;;;BU)", "D:P$rules(D;;FR;;;LS)", "D:P(D;;FR;;;LS)$rules", 'D:P(A;;FA;;;SY)(A;;FA;;;BA)',
        "D:P$($rules.Replace('FR', 'FA'))", "D:P$($rules.Replace('LS', 'NS'))", 'D:P(A;;FA;;;SY)(A;;FA;;;BA)(D;;FR;;;LS)', 'D:P', '') {
        Assert ((ConvertTo-AccessText "O:BAG:BA$other") -cne $plain) "Not reported as a change $other"
    }
    Assert ((ConvertTo-AccessText 'O:BAG:BAD:P') -cne (ConvertTo-AccessText 'O:BAG:BA')) 'An empty and a missing list look the same'
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
    foreach ($owner in 'S-1-5-18', 'S-1-5-32-544', $user.Value) { Assert (Test-SafeOwner $sid $owner) "Owner $owner was reported" }
    Assert (Test-SafeOwner $sid $sid) 'An unchanged owner was reported'
    Assert (!(Test-SafeOwner 'S-1-5-32-544' $sid) -and !(Test-SafeOwner $user.Value 'S-1-5-32-545')) 'An untrusted new owner was ignored'

    # A new file inherits its rules until the service is installed. Saving it must not report a change.
    $inherited = Get-AccessText $path
    $raw = (Get-Acl -LiteralPath $path).Sddl
    Save-EnvDocument $document $gateway
    $after = (Get-Acl -LiteralPath $path).Sddl
    # Keep the exact difference in the log. It depends on the account and its elevation.
    if ($after -cne $raw) { Write-Host "    ignored difference`n      before $raw`n      after  $after" }
    Assert ((Get-AccessText $path) -ceq $inherited -and $inherited -cmatch '^D:\(') "Saving changed inherited access rules. Before: $raw After: $after"
    # An explicit protected list, like Set-RoleAccess in streamio-service.ps1.
    $acl = Get-Acl -LiteralPath $path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($entry in @($user, 'FullControl'), @([Security.Principal.SecurityIdentifier]::new('S-1-5-18'), 'FullControl'),
        @([Security.Principal.SecurityIdentifier]::new('S-1-5-19'), 'Read')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($entry[0], $entry[1], 'None', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $path -AclObject $acl
    $access = Get-AccessText $path
    Assert ($access -cne $inherited) "A real access change was ignored. Before: $inherited After: $access"
    Assert ($access -cmatch '^D:P\(' -and $access -match ';;;LS\)') "Unexpected test access rules $access"
    # The replacement gets the default owner and group of the saving account, so start from other ones where possible.
    # Set-Acl would also write the audit list, which needs an elevated account.
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetOwner($user)
    $acl.SetGroup([Security.Principal.SecurityIdentifier]::new('S-1-1-0'))
    if ($PSVersionTable.PSVersion.Major -ge 6) { [IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]$path, $acl) }
    else { [IO.File]::SetAccessControl($path, $acl) }
    $raw = (Get-Acl -LiteralPath $path).Sddl
    Assert ($raw -cmatch 'G:WD') "Unexpected test group $raw"
    Assert ((Get-AccessText $path) -ceq $access) "Setting the owner changed the access rules. Before: $access After: $(Get-AccessText $path)"
    Save-EnvDocument $document $gateway
    Assert ((Get-Bytes $path) -ceq [Convert]::ToBase64String((ConvertTo-EnvBytes $document))) 'Saved content differs'
    Assert ((Get-AccessText $path) -ceq $access) "Saving changed the access rules. Before: $access After: $(Get-AccessText $path)"
    Assert ((Get-Acl -LiteralPath $path).Sddl -cnotmatch 'G:WD') 'The replacement kept the group, so this check proves nothing'
    $saved = Get-Bytes $path
    Set-EnvValue $document 'REDIS_URL' 'https://hidden-host/'
    Assert-Throws { Save-EnvDocument $document $gateway } '^(?!.*hidden).*REDIS_URL' 'Saving invalid settings'
    Assert ((Get-Bytes $path) -ceq $saved) 'Invalid settings reached the file'
    Save-EnvDocument $document $gateway -AllowIncomplete
    Assert ((Get-EnvValue (Read-EnvDocument $path) 'REDIS_URL') -ceq 'https://hidden-host/') 'Incomplete settings were not saved'
    Assert ((Get-AccessText $path) -ceq $access) "The second save changed the access rules. Before: $access After: $(Get-AccessText $path)"
    Set-EnvValue $document 'REDIS_URL' 'redis://127.0.0.1/'
    # A real change during the replacement must name both states and no setting value.
    & {
        $states = [Collections.Generic.Queue[string]]::new([string[]]('D:P(A;;FA;;;SY)', 'D:P(A;;FA;;;WD)'))
        function Get-AccessText { $states.Dequeue() }
        try { Save-EnvDocument $document $gateway; $message = '' } catch { $message = $_.Exception.Message }
        Assert ($message -clike 'The settings were saved, but*Before: O:S-1-*D:P(A;;FA;;;SY) After: O:S-1-*D:P(A;;FA;;;WD)') "Access change message. $message"
        foreach ($secret in $valid['gateway'].Values) { Assert (!$secret -or $secret.Length -lt 8 -or !$message.Contains($secret)) 'The access message shows a setting value' }
    }
    $document = Read-EnvDocument $path
    [IO.File]::AppendAllText($path, "# other editor`n")
    $saved = Get-Bytes $path
    Assert-Throws { Save-EnvDocument $document $gateway } 'changed by another program' 'Saving over another change'
    Assert ((Get-Bytes $path) -ceq $saved) 'The other change was lost'
    [IO.File]::Delete($path)
    Assert-Throws { Save-EnvDocument $document $gateway } 'Missing' 'Saving a file that does not exist'
    Assert (!(Test-Path -LiteralPath "$path.new") -and !(Test-Path -LiteralPath $path)) 'Unexpected files after saving'

    Start-Group 'WINDOWS_USERS'
    $document = New-Site 'manager'
    $odd = "<a>&'`"\ $chinese"
    foreach ($subs in @(), @('one'), @($odd), @('one', $odd, '2020-01-01')) {
        $rows = @(for ($i = 0; $i -lt $subs.Count; $i++) { [pscustomobject]@{ sub = $subs[$i]; sid = "S-1-5-21-1-2-3-$(1001 + $i)" } })
        $json = ConvertTo-WindowsUsers $rows
        Assert ($json -is [string] -and $json -match '^\[.*\]\z' -and $json -notmatch '[\r\n]') "Not a one-line array $json"
        $back = @(ConvertFrom-WindowsUsers $json)
        Assert ($back.Count -eq $rows.Count) "Expected $($rows.Count) users, got $($back.Count)"
        for ($i = 0; $i -lt $rows.Count; $i++) {
            Assert ($back[$i].sub -ceq $rows[$i].sub -and $back[$i].sid -ceq $rows[$i].sid) 'User round trip'
        }
        Set-EnvValue $document 'WINDOWS_USERS' $json
        $result = Test-EnvDocument $document $manager
        Assert (($result.ExitCode -eq 0) -eq ($rows.Count -gt 0)) "Manager result for $($rows.Count) users. $($result.Message)"
    }
    foreach ($json in '{"sub":"a","sid":"b"}', '[{"sub":"a"}]', '[{"sub":"a","sid":"b","x":1}]', '[{"sub":1,"sid":"b"}]', '[null]', '[', 'x') {
        Assert-Throws { ConvertFrom-WindowsUsers $json } 'must be a JSON array' "User list $json"
    }

    Start-Group 'secrets'
    $first = New-StreamioSecret
    Assert ($first -cmatch '^[0-9a-f]{64}\z' -and $first -cne (New-StreamioSecret)) 'Generated secret'
    $masked = Format-MaskedValue $first
    Assert ($masked -ceq (Format-MaskedValue 'x') -and $masked -ceq (Format-MaskedValue '') -and !$masked.Contains('x')) 'Masked value'

    Start-Group 'service-config.cmd'
    $folder = New-Item -ItemType Directory -Path (Join-Path $Work "cmd ! (& $chinese)")
    $cmd = Join-Path $folder.FullName 'service-config.cmd'
    $source = [IO.File]::ReadAllText((Join-Path $Directory 'service-config.cmd'))
    Assert ($source -notmatch "(?<!`r)`n") 'The shipped service-config.cmd is not CRLF'
    [IO.File]::WriteAllText($cmd, $source)
    $env:STREAMIO_CLIENTS = 'inherited'
    $values = Get-ServiceConfigValues $cmd
    Assert ($values['GATEWAY_PORT'] -ceq '8080' -and $values['STREAMIO_ROLES'] -ceq 'gateway manager' -and
        $values['STREAMIO_CLIENTS'] -ceq 'LocalSubnet' -and $values['STREAMIO_DEPENDENCY_SERVICES'] -ceq '' -and
        $values['STREAMIO_DATA'] -ceq "$env:ProgramData\Streamio") 'Shipped values'
    Set-ServiceConfigValues $cmd @{ GATEWAY_PORT = '8088' }
    Assert ([IO.File]::ReadAllText($cmd) -ceq $source.Replace('GATEWAY_PORT=8080', 'GATEWAY_PORT=8088')) 'More than one line changed'
    Assert ((Get-ServiceConfigValues $cmd)['GATEWAY_PORT'] -ceq '8088') 'New port is not visible'
    # The manager takes the old gateway port in the same change, so only the final values count.
    Set-ServiceConfigValues $cmd @{ GATEWAY_PORT = '8100'; SESSION_MANAGER_PORT = '8088' }
    Set-ServiceConfigValues $cmd @{ STREAMIO_DEPENDENCY_SERVICES = 'postgresql-x64-16 MSSQL$SITE'; STREAMIO_ROLES = 'manager'; STREAMIO_CLIENTS = '192.0.2.0/24' }
    $values = Get-ServiceConfigValues $cmd
    Assert ($values['STREAMIO_DEPENDENCY_SERVICES'] -ceq 'postgresql-x64-16 MSSQL$SITE' -and $values['STREAMIO_ROLES'] -ceq 'manager' -and
        $values['STREAMIO_CLIENTS'] -ceq '192.0.2.0/24' -and $values['SESSION_MANAGER_PORT'] -ceq '8088') 'Several values'

    # An older site file has no role lines, and may contain bytes in another encoding.
    $old = ($source -split "`r`n" | Where-Object { $_ -notmatch 'STREAMIO_ROLES|DEPENDENCY_SERVICES|start-streamio' }) -join "`r`n"
    $old = $old.Replace('@echo off', "@echo off`r`nrem GATEWAY_PORT=1 site note " + [char]0xA4 + [char]0xE5)
    [IO.File]::WriteAllBytes($cmd, [Text.Encoding]::GetEncoding(28591).GetBytes($old))
    Assert ((Get-ServiceConfigValues $cmd)['STREAMIO_ROLES'] -ceq '') 'A missing line has no value'
    Set-ServiceConfigValues $cmd @{ STREAMIO_ROLES = 'gateway'; STREAMIO_DEPENDENCY_SERVICES = 'Redis' }
    $inserted = "set `"STREAMIO_ROLES=gateway`"`r`nset `"STREAMIO_DEPENDENCY_SERVICES=Redis`"`r`nexit /b 0"
    Assert ([Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($cmd)) -ceq $old.Replace('exit /b 0', $inserted)) 'Inserted lines'

    [IO.File]::WriteAllText($cmd, $source)
    $clean = Get-Bytes $cmd
    $rejected = @(
        @('GATEWAY_PORT', '8080" & echo PWNED & rem "'), @('GATEWAY_PORT', '%PATH%'), @('GATEWAY_PORT', '8080^'),
        @('GATEWAY_PORT', "8080`n"), @('GATEWAY_PORT', "8080`r`necho PWNED"), @('GATEWAY_PORT', ''), @('GATEWAY_PORT', '0'),
        @('GATEWAY_PORT', '65536'), @('GATEWAY_PORT', '9001'), @('GATEWAY_PORT', '9100'), @('SESSION_MANAGER_PORT', '8080'),
        @('STREAMIO_CLIENTS', "LocalSubnet$([char]0)"), @('STREAMIO_CLIENTS', "LocalSubnet$([char]0x200D)"), @('STREAMIO_CLIENTS', '0.0.0.0/0'),
        @('STREAMIO_CLIENTS', '192.0.2.0/33'), @('STREAMIO_CLIENTS', '192.0.2'), @('STREAMIO_CLIENTS', '::1'), @('STREAMIO_CLIENTS', ''),
        @('STREAMIO_ROLES', ''), @('STREAMIO_ROLES', 'gateway gateway'), @('STREAMIO_ROLES', 'local'), @('STREAMIO_ROLES', "manager`n"),
        @('STREAMIO_DEPENDENCY_SERVICES', 'a&b'), @('STREAMIO_DEPENDENCY_SERVICES', 'a*'), @('STREAMIO_DEPENDENCY_SERVICES', "a`n"),
        @('STREAMIO_DATA', 'C:\Other'), @('PATH', 'x'), @('gateway_port', '8081')
    )
    foreach ($case in $rejected) {
        Assert-Throws { Set-ServiceConfigValues $cmd @{ $case[0] = $case[1] } } 'Invalid value' "$($case[0]) with a bad value"
        Assert ((Get-Bytes $cmd) -ceq $clean) "A rejected $($case[0]) changed the file"
    }
    $line = 'set "GATEWAY_PORT=8080"'
    foreach ($replacement in "$line`r`n$line", 'set GATEWAY_PORT=8080', "$line & rem x", "if defined X $line", 'set /a "GATEWAY_PORT = 8080"') {
        [IO.File]::WriteAllText($cmd, $source.Replace($line, $replacement))
        $edited = Get-Bytes $cmd
        Assert-Throws { Set-ServiceConfigValues $cmd @{ GATEWAY_PORT = '8081' } } 'Use a text editor' "Hand-edited form $replacement"
        Assert ((Get-Bytes $cmd) -ceq $edited) 'A hand-edited file changed'
    }
    # The line is standard but cmd never reaches it, so the read-back must restore the file.
    [IO.File]::WriteAllText($cmd, $source.Replace($line, "exit /b 0`r`n$line"))
    $edited = Get-Bytes $cmd
    Assert-Throws { Set-ServiceConfigValues $cmd @{ GATEWAY_PORT = '8081' } } 'Restored' 'A value without effect'
    Assert ((Get-Bytes $cmd) -ceq $edited) 'The original file was not restored'
    $env:STREAMIO_CLIENTS = $null

    Start-Group 'log tail'
    $log = Join-Path $Work 'service.log'
    $writer = [IO.FileStream]::new($log, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]'ReadWrite, Delete')
    try {
        Assert (@(Get-FileTail $log 5).Count -eq 0) 'Empty log'
        $bytes = [Text.Encoding]::UTF8.GetBytes((1..40000 | ForEach-Object { "line $_ $chinese`r`n" }) -join '')
        $writer.Write($bytes, 0, $bytes.Length)
        $writer.Flush()
        $tail = @(Get-FileTail $log 3)
        Assert (($tail -join '|') -ceq "line 39998 $chinese|line 39999 $chinese|line 40000 $chinese") "Log tail $($tail -join '|')"
        $all = @(Get-FileTail $log 100000)
        Assert ($all.Count -gt 100 -and $all[0] -match '^line \d+ ') 'The first partial line was not dropped'
    } finally { $writer.Dispose() }

    $after = @(Get-ChildItem Env: | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join "`n"
    Assert ($before -ceq $after) 'The environment changed'
    Write-Host "OK $($PSVersionTable.PSVersion)"
    exit 0
} catch {
    Write-Host "FAIL [$script:group] $($_.Exception.Message)"
    Write-Host $_.ScriptStackTrace
    exit 1
}
'@
$script = Join-Path $work 'driver.ps1'
Set-Content -LiteralPath $script -Value $driver -Encoding Ascii

# The two runs share nothing, so run them at the same time.
$inbox = "$env:SystemRoot\System32\WindowsPowerShell\v1.0"
$runs = foreach ($engine in @(
    @{ Name = 'Windows PowerShell 5.1'; Exe = "$inbox\powershell.exe"; Modules = "$inbox\Modules" },
    @{ Name = 'PowerShell 7'; Exe = (Get-Process -Id $PID).Path; Modules = $null }
)) {
    $folder = New-Item -ItemType Directory -Path (Join-Path $work $engine.Name.Replace(' ', '-'))
    $start = [Diagnostics.ProcessStartInfo]::new($engine.Exe)
    foreach ($item in '-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','RemoteSigned','-File',$script,
        '-Directory',$Directory,'-Work',$folder.FullName) { $start.ArgumentList.Add($item) }
    if ($engine.Modules) { $start.Environment['PSModulePath'] = $engine.Modules }
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    @{ Name = $engine.Name; Process = $process; Out = $process.StandardOutput.ReadToEndAsync(); Err = $process.StandardError.ReadToEndAsync() }
}
$failed = @()
foreach ($run in $runs) {
    if (!$run.Process.WaitForExit(300000)) { $run.Process.Kill($true); $run.Process.WaitForExit() }
    Write-Host $run.Name
    Write-Host ($run.Out.Result + $run.Err.Result).TrimEnd()
    if ($run.Process.ExitCode -ne 0) { $failed += $run.Name }
    $run.Process.Dispose()
}
if ($failed.Count) { throw "Config library checks failed on $($failed -join ', '). Inspect $work." }
# Only clean up the dedicated temporary directory created by this invocation.
Remove-Item -LiteralPath $work -Recurse -Force
Write-Host 'PASS config library on Windows PowerShell 5.1 and PowerShell 7'

$screen = Join-Path $Directory 'streamio-ui.ps1'
$output = & "$inbox\powershell.exe" -NoLogo -NoProfile -STA -NonInteractive -ExecutionPolicy RemoteSigned -File $screen -SelfTest 2>&1 | Out-String
if ($LASTEXITCODE -ne 0 -or $output -notmatch 'UI self-test OK') { throw "UI self-test failed with $LASTEXITCODE. $output" }
Write-Host 'PASS UI self-test'
# The screen must go through the config library and the .cmd files.
foreach ($word in 'nssm','netsh','sc.exe','--check-config','Set-Acl') {
    if (Select-String -LiteralPath $screen -SimpleMatch -Pattern $word -Quiet) { throw "streamio-ui.ps1 must not use $word directly." }
}
Write-Host 'PASS UI layer boundaries'
$global:LASTEXITCODE = 0
