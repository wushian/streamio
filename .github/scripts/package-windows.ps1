# Run after cargo build --release. Package only known binaries and runtime files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    [Parameter(Mandatory)][string]$GstRoot,
    [string]$ReleaseDir = 'target/release',
    [string]$OutputDir = 'dist',
    [string]$NssmPath
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "streamio-package-$([guid]::NewGuid())")
$stage = Join-Path $work.FullName 'stage'
$plugins = Join-Path $stage 'lib/gstreamer-1.0'
New-Item -ItemType Directory -Path $plugins -Force | Out-Null
$programs = 'streamio', 'streamio-gateway', 'streamio-session-manager'
foreach ($program in $programs) {
    Copy-Item -LiteralPath (Join-Path $ReleaseDir "$program.exe") -Destination $stage
}
foreach ($file in 'README.md','LICENSE','COPYING') {
    Copy-Item -LiteralPath $file -Destination $stage
}
# Ship the tools at the archive root. Never copy a live configuration or log.
$deploy = @(
    'install-service.cmd', 'uninstall-service.cmd', 'service-config.cmd', 'service-control.cmd',
    'run-console.cmd', 'add-firewall-rule.cmd', 'remove-firewall-rule.cmd',
    'start-streamio.cmd', 'streamio-config.ps1', 'streamio-ui.cmd', 'streamio-ui.ps1',
    'streamio-service.ps1', 'get-nssm.cmd', 'get-nssm.ps1', 'gateway.env.example', 'manager.env.example'
)
foreach ($file in $deploy) {
    $source = Join-Path 'deploy/windows' $file
    if ($file.EndsWith('.env.example')) {
        foreach ($line in Get-Content -LiteralPath $source) {
            if ($line -notmatch '^(#.*|[A-Z_]+=|WINDOWS_USERS=\[\]|REDIS_URL=redis://127\.0\.0\.1/|[A-Z_]+=http://127\.0\.0\.1:(8080|9100)(/auth/callback)?)?$') {
                throw "Site configuration detected in $file"
            }
        }
    }
    Copy-Item -LiteralPath $source -Destination $stage
}
& ./deploy/windows/get-nssm.ps1 -Directory $stage -Source $NssmPath
Get-ChildItem -LiteralPath (Join-Path $GstRoot 'bin') -Filter '*.dll' -File |
    Copy-Item -Destination $stage
# Keep the scanner beside its DLLs. setup_bundled_gstreamer selects this path on Windows.
Copy-Item -LiteralPath (Join-Path $GstRoot 'libexec/gstreamer-1.0/gst-plugin-scanner.exe') -Destination $stage
$required = @(
    'coreelements','app','videoconvertscale','videoparsersbad','typefindfunctions',
    'rtp','rtpmanager','webrtc','nice','dtls','srtp','sctp','d3d11','x264',
    'audioconvert','audioresample','opus'
)
$optional = 'videorate','sdpelem','wasapi','wasapi2','mediafoundation','nvcodec','amfcodec','qsv'
foreach ($plugin in $required + $optional) {
    $source = Join-Path $GstRoot "lib/gstreamer-1.0/gst$plugin.dll"
    if (($plugin -in $required) -or (Test-Path -LiteralPath $source)) {
        Copy-Item -LiteralPath $source -Destination $plugins
    }
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$name = "streamio-$Version-windows-x86_64.zip"
$archive = Join-Path $work.FullName $name
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $archive)
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entries = $zip.Entries.FullName -replace '\\','/'
    $expected = @('LICENSE','COPYING','README.md','gst-plugin-scanner.exe','gstreamer-1.0-0.dll')
    $expected += $deploy + 'nssm.exe'
    $expected += $programs | ForEach-Object { "$_.exe" }
    $expected += $required | ForEach-Object { "lib/gstreamer-1.0/gst$_.dll" }
    foreach ($path in $expected) {
        if ($path -notin $entries) { throw "Missing $path" }
    }
    foreach ($entry in $zip.Entries) {
        $path = $entry.FullName.Replace('\','/')
        if (!$entry.Length -or ($path -notin $expected -and $path -notmatch '^(lib/gstreamer-1\.0/)?[a-z0-9_.+-]+\.dll$')) {
            throw "Unexpected or empty archive entry $path"
        }
    }
} finally { $zip.Dispose() }

# Exercise the archived programs without falling back to the build machine's GStreamer.
$check = Join-Path $work.FullName 'verify'
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $check)
$oldPath = $env:PATH
try {
    $env:PATH = "$env:SystemRoot\System32;$env:SystemRoot"
    foreach ($program in $programs) {
        $reported = & (Join-Path $check "$program.exe") --version
        if ($LASTEXITCODE -ne 0 -or "$reported" -ne "$program $Version") {
            throw "$program version check failed ($reported)"
        }
        Write-Host $reported
    }
} finally { $env:PATH = $oldPath }
& "$PSScriptRoot/test-windows-deploy.ps1" -Directory $check -Version $Version
& "$PSScriptRoot/test-windows-config.ps1" -Directory $check

$destination = Join-Path $OutputDir $name
Copy-Item -LiteralPath $archive -Destination $destination -Force
Get-Item -LiteralPath $destination | Select-Object Name, Length
# Only clean up the dedicated temporary directory created by this invocation.
$resolved = (Resolve-Path -LiteralPath $work.FullName).Path
if ((Split-Path -Parent $resolved) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
    (Split-Path -Leaf $resolved) -match '^streamio-package-[a-f0-9-]{36}$') {
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
