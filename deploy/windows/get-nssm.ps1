# A release already contains the pinned binary. Download only for recovery or CI.
param([string]$Directory = $PSScriptRoot, [string]$Source)
$ErrorActionPreference = 'Stop'
$exeHash = 'F689EE9AF94B00E9E3F0BB072B34CAAF207F32DCB4F5782FC9CA351DF9A06C97'
$zipHash = '727D1E42275C605E0F04ABA98095C38A8E1E46DEF453CDFFCE42869428AA6743'
$target = Join-Path $Directory 'nssm.exe'
function Confirm-StreamioHash($Path, $Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "SHA-256 mismatch for $Path"
    }
}
if (Test-Path -LiteralPath $target) {
    Confirm-StreamioHash $target $exeHash
    Write-Host 'Verified NSSM 2.24 win64'
    return
}
if (!$Source) {
    $temp = Join-Path ([IO.Path]::GetTempPath()) "streamio-nssm-$([guid]::NewGuid())"
    New-Item -ItemType Directory -Path $temp | Out-Null
    $zip = Join-Path $temp 'nssm-2.24.zip'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest 'https://nssm.cc/release/nssm-2.24.zip' -OutFile $zip -UseBasicParsing -TimeoutSec 90
    Confirm-StreamioHash $zip $zipHash
    $Source = Join-Path $temp 'nssm.exe'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('nssm-2.24/win64/nssm.exe'), $Source)
    } finally { $archive.Dispose() }
}
Confirm-StreamioHash $Source $exeHash
[IO.File]::Copy($Source, $target, $false)
Confirm-StreamioHash $target $exeHash
Write-Host 'Verified NSSM 2.24 win64'
