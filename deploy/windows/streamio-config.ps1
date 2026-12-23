# Shared reader and writer for service.env and service-config.cmd. Windows PowerShell 5.1 and PowerShell 7.
# Dot-source this file. It only defines functions and never prints a setting value.
# The executables decide whether a configuration is valid. This file only preserves and edits the text.

function Split-ConfigLines([string]$Text) {
    # Same line rules as str::lines in types/src/service_config.rs, keeping each original line ending.
    $lines = [Collections.Generic.List[object]]::new()
    $start = 0
    while ($start -lt $Text.Length) {
        $end = $Text.IndexOf([char]10, $start)
        if ($end -lt 0) {
            $body = $Text.Substring($start)
            $ending = ''
            $start = $Text.Length
        } else {
            $body = $Text.Substring($start, $end - $start)
            $ending = "`n"
            if ($body.Length -and $body[$body.Length - 1] -eq [char]13) {
                $body = $body.Substring(0, $body.Length - 1)
                $ending = "`r`n"
            }
            $start = $end + 1
        }
        $lines.Add([pscustomobject]@{ Text = $body; Ending = $ending; Kind = ''; Key = $null; Value = $null })
    }
    , $lines
}

function Get-MainEnding($Lines) {
    $crlf = @($Lines | Where-Object { $_.Ending.Length -eq 2 }).Count
    $lf = @($Lines | Where-Object { $_.Ending.Length -eq 1 }).Count
    if ($lf -gt $crlf) { "`n" } else { "`r`n" }
}

function Test-SameBytes([byte[]]$Left, [byte[]]$Right) {
    [Convert]::ToBase64String($Left) -ceq [Convert]::ToBase64String($Right)
}

# ---- service.env ----

function Read-EnvDocument([string]$Path) {
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $bytes = [IO.File]::ReadAllBytes($full)
    try { $text = [Text.UTF8Encoding]::new($false, $true).GetString($bytes) }
    catch { throw "$full is not valid UTF-8." }
    $content = $text.TrimStart([char]0xFEFF)
    $lines = Split-ConfigLines $content
    foreach ($line in $lines) {
        $equals = $line.Text.IndexOf([char]'=')
        if (!$line.Text.Trim().Length) { $line.Kind = 'blank' }
        elseif ($line.Text.TrimStart()[0] -eq [char]'#') { $line.Kind = 'comment' }
        elseif ($equals -lt 0 -or $line.Text.IndexOfAny([char[]](0, 13), $equals) -ge 0) { $line.Kind = 'invalid' }
        else {
            $line.Kind = 'setting'
            $line.Key = $line.Text.Substring(0, $equals)
            $line.Value = $line.Text.Substring($equals + 1)
        }
    }
    [pscustomobject]@{
        Path = $full
        Bytes = $bytes
        HasBom = $content.Length -ne $text.Length
        Prefix = $text.Substring(0, $text.Length - $content.Length)
        Lines = $lines
    }
}

function ConvertTo-EnvBytes($Document) {
    $text = [Text.StringBuilder]::new($Document.Prefix)
    foreach ($line in $Document.Lines) { [void]$text.Append($line.Text).Append($line.Ending) }
    , [Text.UTF8Encoding]::new($false, $true).GetBytes($text.ToString())
}

function Get-EnvValue($Document, [string]$Key) {
    foreach ($line in $Document.Lines) {
        if ($line.Kind -eq 'setting' -and $line.Key -ceq $Key) { return $line.Value }
    }
}

function Set-EnvValue($Document, [string]$Key, [string]$Value) {
    if ($Key -cnotmatch '^[A-Z][A-Z0-9_]*\z') { throw 'Invalid setting name.' }
    if ($Value.IndexOfAny([char[]](0, 10, 13)) -ge 0) { throw "$Key must stay on one line." }
    foreach ($line in $Document.Lines) {
        if ($line.Kind -eq 'setting' -and $line.Key -ceq $Key) {
            $line.Value = $Value
            $line.Text = "$Key=$Value"
            return
        }
    }
    $main = Get-MainEnding $Document.Lines
    $ending = $main
    if ($Document.Lines.Count) {
        # A file without a final newline keeps that style after the new last line.
        $last = $Document.Lines[$Document.Lines.Count - 1]
        if (!$last.Ending) { $last.Ending = $main; $ending = '' }
    }
    $Document.Lines.Add([pscustomobject]@{
        Text = "$Key=$Value"; Ending = $ending; Kind = 'setting'; Key = $Key; Value = $Value
    })
}

function Remove-EnvValue($Document, [string]$Key) {
    for ($i = $Document.Lines.Count - 1; $i -ge 0; $i--) {
        if ($Document.Lines[$i].Kind -eq 'setting' -and $Document.Lines[$i].Key -ceq $Key) { $Document.Lines.RemoveAt($i) }
    }
}

function Get-EnvSchema([string]$Role) {
    # Layout only. Names and required flags mirror types/src/service_config.rs.
    $rows = if ($Role -eq 'gateway') {
        @(
            @('JWT_SECRET', $true, $true, 'secret'), @('VDI_SECRET', $true, $true, 'secret'),
            @('DATABASE_URL', $true, $true, 'url'), @('REDIS_URL', $true, $true, 'url'),
            @('GATEWAY_ORIGIN', $true, $false, 'url'), @('OIDC_ISSUER_URL', $true, $false, 'url'),
            @('OIDC_CLIENT_ID', $true, $false, 'text'), @('OIDC_CLIENT_SECRET', $true, $true, 'text'),
            @('OIDC_REDIRECT_URI', $true, $false, 'url'), @('ADMIN_SUBS', $false, $false, 'text')
        )
    } elseif ($Role -eq 'manager') {
        @(
            @('VDI_SECRET', $true, $true, 'secret'), @('HOST_ID', $true, $false, 'uuid'),
            @('GATEWAY_URL', $true, $false, 'url'), @('SESSION_MANAGER_URL', $true, $false, 'url'),
            @('WINDOWS_USERS', $true, $false, 'users'), @('HOST_LABEL', $false, $false, 'text'),
            @('MAX_SESSIONS', $false, $false, 'number')
        )
    } else { throw 'Expected gateway or manager.' }
    foreach ($row in $rows) {
        [pscustomobject]@{ Key = $row[0]; Required = $row[1]; Masked = $row[2]; Kind = $row[3] }
    }
}

function Get-EnvProblems($Document, [string]$Role) {
    # Format hints for an editor. A line that is not a known setting may hold a misplaced secret,
    # so it is reported by number only.
    $known = @((Get-EnvSchema $Role).Key)
    $seen = @{}
    for ($i = 0; $i -lt $Document.Lines.Count; $i++) {
        $line = $Document.Lines[$i]
        $number = $i + 1
        $key = $null
        $text = $null
        if ($line.Kind -eq 'invalid') { $text = "Line $number is not KEY=value." }
        elseif ($line.Kind -eq 'setting') {
            if ($line.Key -cnotin $known) { $text = "Line $number has an unknown setting name." }
            else {
                $key = $line.Key
                if ($seen.ContainsKey($key)) { $text = "Line $number repeats $key." }
                elseif ($line.Value.Trim().Length -ne $line.Value.Length) {
                    $text = "$key has leading or trailing spaces on line $number."
                }
                $seen[$key] = $true
            }
        }
        if ($text) { [pscustomobject]@{ Line = $number; Key = $key; Text = $text } }
    }
}

function Invoke-ConfigCheck([string]$Exe, [string]$Path) {
    # Windows PowerShell turns redirected native stderr into errors, so do not stop on them here.
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    if (!(Test-Path -LiteralPath $Exe -PathType Leaf)) { throw "Missing $Exe" }
    $previous = $env:STREAMIO_CONFIG_FILE
    try {
        $env:STREAMIO_CONFIG_FILE = $Path
        $global:LASTEXITCODE = $null
        $output = & $Exe --check-config 2>&1
        $code = $global:LASTEXITCODE
    } finally { $env:STREAMIO_CONFIG_FILE = $previous }
    if ($null -eq $code) { throw "Could not run $Exe" }
    $message = (@($output | ForEach-Object { "$_" }) -join ' ') -replace '\x1b\[[0-9;]*m', '' -replace '\s+', ' '
    [pscustomobject]@{ ExitCode = $code; Message = $message.Trim() }
}

function Test-EnvDocument($Document, [string]$Exe) {
    # The candidate stays in the private data directory and never outlives this call.
    $candidate = "$($Document.Path).new"
    try {
        [IO.File]::WriteAllBytes($candidate, (ConvertTo-EnvBytes $Document))
        Invoke-ConfigCheck $Exe $candidate
    } finally { [IO.File]::Delete($candidate) }
}

function Assert-EnvUnchanged($Document) {
    if (!(Test-Path -LiteralPath $Document.Path -PathType Leaf)) { throw "Missing $($Document.Path)" }
    if (!(Test-SameBytes ([IO.File]::ReadAllBytes($Document.Path)) $Document.Bytes)) {
        throw "$($Document.Path) was changed by another program. Reload it and try again."
    }
}

function ConvertTo-AccessText([string]$Sddl) {
    # Only what decides access: the protected flag and the allow and deny rules in order.
    # The primary group, the audit list and the inheritance markers grant nothing, and a replacement may change them.
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($Sddl)
    $rules = $descriptor.DiscretionaryAcl
    if ($null -eq $rules) { return 'D:NO_ACCESS_CONTROL' }
    $seen = @{}
    for ($i = 0; $i -lt $rules.Count; $i++) {
        $rule = $rules[$i]
        $rule.AceFlags = [Security.AccessControl.AceFlags]([int]$rule.AceFlags -band 0xEF) # without Inherited
        $bytes = [byte[]]::new($rule.BinaryLength)
        $rule.GetBinaryForm($bytes, 0)
        $id = [Convert]::ToBase64String($bytes)
        # The first match decides, so a later copy of the same rule has no effect.
        if ($seen.ContainsKey($id)) { $rules.RemoveAce($i); $i-- } else { $seen[$id] = $true }
    }
    # Clear DiscretionaryAclAutoInheritRequired and DiscretionaryAclAutoInherited.
    $descriptor.SetFlags([Security.AccessControl.ControlFlags]([int]$descriptor.ControlFlags -band 0xFAFF))
    $descriptor.GetSddlForm([Security.AccessControl.AccessControlSections]::Access)
}

function Get-AccessText([string]$Path) { ConvertTo-AccessText (Get-Acl -LiteralPath $Path).Sddl }

function Get-OwnerSid([string]$Path) {
    (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Value
}

function Test-SafeOwner([string]$Before, [string]$After) {
    # The replacement belongs to whoever saves it, often Administrators instead of a user.
    # Accept the same owners as the checks before an installation, PathGuard in setup/StreamioSetup.Core.
    $After -ceq $Before -or
        $After -cin 'S-1-5-18', 'S-1-5-32-544', [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
}

function Save-EnvDocument($Document, [string]$Exe, [switch]$AllowIncomplete) {
    Assert-EnvUnchanged $Document
    $result = Test-EnvDocument $Document $Exe
    if ($result.ExitCode -and !$AllowIncomplete) {
        throw "The settings were not saved. $($result.Message)"
    }
    $bytes = ConvertTo-EnvBytes $Document
    $candidate = "$($Document.Path).new"
    try {
        [IO.File]::WriteAllBytes($candidate, $bytes)
        Assert-EnvUnchanged $Document
        $access = Get-AccessText $Document.Path
        $owner = Get-OwnerSid $Document.Path
        # Replace keeps the access rules of the existing file, but not its owner or group.
        # Moving or copying over it keeps none of them.
        [IO.File]::Replace($candidate, $Document.Path, [NullString]::Value)
    } finally { [IO.File]::Delete($candidate) }
    if (!(Test-SameBytes ([IO.File]::ReadAllBytes($Document.Path)) $bytes)) {
        throw "$($Document.Path) does not contain the saved settings. Reload it and check."
    }
    $newAccess = Get-AccessText $Document.Path
    $newOwner = Get-OwnerSid $Document.Path
    if ($newAccess -cne $access -or !(Test-SafeOwner $owner $newOwner)) {
        # Account identifiers and access rules only. No setting value belongs in this message.
        throw "The settings were saved, but the owner or access rules of $($Document.Path) changed. Run install-service.cmd to restore them. Before: O:$owner $access After: O:$newOwner $newAccess"
    }
    $Document.Bytes = $bytes
}

function ConvertFrom-WindowsUsers([string]$Json) {
    if (!$Json.Trim()) { return }
    $usage = 'WINDOWS_USERS must be a JSON array of objects with only sub and sid text fields.'
    if ($Json.TrimStart()[0] -ne [char]'[') { throw $usage }
    try { $parsed = ConvertFrom-Json -InputObject $Json -ErrorAction Stop } catch { throw $usage }
    foreach ($row in @($parsed)) {
        $names = @(if ($null -ne $row) { $row.PSObject.Properties | ForEach-Object { $_.Name } })
        # Reject anything that a round trip would silently drop or rewrite.
        if ($names.Count -ne 2 -or 'sub' -cnotin $names -or 'sid' -cnotin $names -or
            $row.sub -isnot [string] -or $row.sid -isnot [string]) { throw $usage }
        [pscustomobject]@{ sub = $row.sub; sid = $row.sid }
    }
}

function ConvertTo-WindowsUsers($Rows) {
    $list = @(foreach ($row in $Rows) {
        if ($null -ne $row) { [pscustomobject][ordered]@{ sub = "$($row.sub)"; sid = "$($row.sid)" } }
    })
    ConvertTo-Json -InputObject $list -Compress
}

function New-StreamioSecret {
    $bytes = [byte[]]::new(32)
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
}

function Format-MaskedValue([string]$Value) {
    # Always the same text, so neither the length nor an empty value shows.
    '********'
}

# ---- service-config.cmd ----

function Get-ServiceConfigKeys {
    'STREAMIO_DATA', 'GATEWAY_PORT', 'SESSION_MANAGER_PORT', 'STREAMIO_LOCAL_PORT',
    'STREAMIO_CLIENTS', 'STREAMIO_ROLES', 'STREAMIO_DEPENDENCY_SERVICES'
}

function Get-ServiceConfigValues([string]$Path) {
    # Let cmd evaluate the file, so the result is what every .cmd entry point sees.
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    if (!(Test-Path -LiteralPath $full -PathType Leaf)) { throw "Missing $full" }
    $keys = @(Get-ServiceConfigKeys)
    # Do not mistake an inherited variable for a line in the file.
    $clear = ($keys | ForEach-Object { "set `"$_=`"" }) -join ' & '
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot 'System32\cmd.exe'))
    $start.Arguments = "/d /u /v:off /s /c `"$clear & call `".\$(Split-Path -Leaf $full)`" >nul 2>nul && set`""
    $start.WorkingDirectory = Split-Path -Parent $full
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.Encoding]::Unicode
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.Close()
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode) { throw "$full failed with exit code $($process.ExitCode)." }
    } finally { $process.Dispose() }
    $values = [ordered]@{}
    foreach ($key in $keys) { $values[$key] = '' }
    foreach ($line in $output -split '\r?\n') {
        $equals = $line.IndexOf([char]'=')
        if ($equals -gt 0 -and $line.Substring(0, $equals) -in $keys) {
            $values[$line.Substring(0, $equals)] = $line.Substring($equals + 1)
        }
    }
    $values
}

function Test-ServiceConfigValue([string]$Key, [string]$Value, $All) {
    # An elevated cmd runs this file, so allow only known shapes. Use \z because $ also accepts a final newline.
    if ($Value -cnotmatch '^[A-Za-z0-9 _.$/-]*\z') { return $false }
    if ($Key -cin 'GATEWAY_PORT', 'SESSION_MANAGER_PORT', 'STREAMIO_LOCAL_PORT') {
        if ($Value -cnotmatch '^[1-9][0-9]{0,4}\z' -or [int]$Value -gt 65535) { return $false }
        if ($Key -ceq 'GATEWAY_PORT') {
            if ([int]$Value -ge 9001 -and [int]$Value -le 9999) { return $false }
            if ($All -and $Value -eq $All['SESSION_MANAGER_PORT']) { return $false }
        }
        if ($Key -ceq 'SESSION_MANAGER_PORT' -and $All -and $Value -eq $All['GATEWAY_PORT']) { return $false }
        return $true
    }
    if ($Key -ceq 'STREAMIO_CLIENTS') {
        if ($Value -eq 'LocalSubnet') { return $true }
        $parts = $Value.Split('/')
        $ip = $null
        return $parts.Count -le 2 -and [Net.IPAddress]::TryParse($parts[0], [ref]$ip) -and
            $ip.AddressFamily -eq 'InterNetwork' -and $ip.ToString() -ceq $parts[0] -and
            !$ip.Equals([Net.IPAddress]::Any) -and !$ip.Equals([Net.IPAddress]::Broadcast) -and
            ($parts.Count -eq 1 -or $parts[1] -cmatch '^([1-9]|[12][0-9]|3[0-2])\z')
    }
    if ($Key -ceq 'STREAMIO_ROLES') { return $Value -cmatch '^(gateway|manager|gateway manager|manager gateway)\z' }
    if ($Key -ceq 'STREAMIO_DEPENDENCY_SERVICES') {
        return $Value -cmatch '^([A-Za-z0-9_.$-]+( [A-Za-z0-9_.$-]+)*)?\z'
    }
    $false
}

function Set-ServiceConfigValues([string]$Path, [hashtable]$Changes) {
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $expected = Get-ServiceConfigValues $full
    foreach ($key in $Changes.Keys) { if ($expected.Contains($key)) { $expected[$key] = "$($Changes[$key])" } }
    foreach ($key in $Changes.Keys) {
        if (!(Test-ServiceConfigValue $key "$($Changes[$key])" $expected)) { throw "Invalid value for $key. Nothing was saved." }
    }
    $unsupported = "$full was edited into a form that cannot be updated here. Use a text editor."
    $original = [IO.File]::ReadAllBytes($full)
    # Latin-1 maps every byte to one character, so untouched lines keep their exact bytes.
    $latin = [Text.Encoding]::GetEncoding(28591)
    $lines = Split-ConfigLines $latin.GetString($original)
    # Fixed key order makes the inserted lines predictable.
    foreach ($key in @(Get-ServiceConfigKeys | Where-Object { $Changes.ContainsKey($_) })) {
        $text = "set `"$key=$($expected[$key])`""
        $found = @($lines | Where-Object {
            $_.Text -notmatch '^\s*@?\s*(rem\b|::)' -and $_.Text -match "(^|[^A-Za-z0-9_])$key\s*="
        })
        if ($found.Count -gt 1) { throw $unsupported }
        if ($found.Count) {
            if ($found[0].Text -cnotmatch "^set `"$key=[^`"]*`"\z") { throw $unsupported }
            $found[0].Text = $text
            continue
        }
        $exit = -1
        for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i].Text -match '^\s*exit /b 0\s*\z') { $exit = $i } }
        if ($exit -lt 0) { throw $unsupported }
        $lines.Insert($exit, [pscustomobject]@{ Text = $text; Ending = (Get-MainEnding $lines) })
    }
    $content = [Text.StringBuilder]::new()
    foreach ($line in $lines) { [void]$content.Append($line.Text).Append($line.Ending) }
    try {
        [IO.File]::WriteAllBytes($full, $latin.GetBytes($content.ToString()))
        $actual = Get-ServiceConfigValues $full
        foreach ($key in $expected.Keys) {
            if ($actual[$key] -cne $expected[$key]) { throw "$key did not take effect." }
        }
    } catch {
        [IO.File]::WriteAllBytes($full, $original)
        throw "Restored $full. $($_.Exception.Message)"
    }
}

# ---- logs ----

function Get-FileTail([string]$Path, [int]$Lines) {
    # NSSM keeps the log open and renames it on rotation, so share every kind of access.
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $stream = [IO.FileStream]::new($full, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete')
    try {
        $size = [int][Math]::Min($stream.Length, 262144)
        $partial = $size -lt $stream.Length
        [void]$stream.Seek(-$size, [IO.SeekOrigin]::End)
        $buffer = [byte[]]::new($size)
        $count = 0
        while ($count -lt $size) {
            $read = $stream.Read($buffer, $count, $size - $count)
            if (!$read) { break }
            $count += $read
        }
    } finally { $stream.Dispose() }
    $rows = Split-ConfigLines ([Text.Encoding]::UTF8.GetString($buffer, 0, $count))
    if ($partial -and $rows.Count -gt 1) { $rows.RemoveAt(0) }
    $rows | Select-Object -Last $Lines | ForEach-Object { $_.Text }
}
