#Requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Install','Verify','Remove')][string]$Action = 'Verify')

$ErrorActionPreference = 'Stop'
$pins = Join-Path $PSScriptRoot '../src/VideoDownload/Infrastructure/Extraction/requirements.txt'
$packages = foreach ($line in Get-Content -LiteralPath $pins) {
    if ($line -notmatch '^([\w-]+)==([\d.]+) --hash=sha256:([a-f0-9]{64})$') {
        throw 'Invalid extraction lock file.'
    }
    [pscustomobject]@{
        Version = $Matches[2]
        File = $Matches[1].Replace('-', '_') + '-' + $Matches[2] + '-py3-none-any.whl'
        SHA = $Matches[3]
    }
}
$version = $packages[0].Version + '-ejs' + $packages[1].Version
$folder = Join-Path $env:LOCALAPPDATA "Shiliu/tools/extraction/$version"
$pointer = "$folder.active.json"
if ($Action -eq 'Verify' -and (Test-Path -LiteralPath $pointer)) {
    $state = Get-Content -Raw -LiteralPath $pointer | ConvertFrom-Json
    if ($null -ne $state.Active) {
        $installation = ([guid]$state.Active).ToString('N')
        $folder = "$folder-$installation"
    }
}
if ($Action -eq 'Remove' -and (Test-Path -LiteralPath $pointer)) {
    $state = Get-Content -Raw -LiteralPath $pointer | ConvertFrom-Json
    if ($null -ne $state.Active -and $null -eq $state.Previous) {
        throw 'The original installation is the rollback target. Roll back before removing it.'
    }
    if ($null -ne $state.Active) {
        Write-Output 'Removing only the original installation. Other installations remain active.'
    }
}
if ($Action -eq 'Install') {
    $python = Join-Path $env:LOCALAPPDATA 'Programs/Python/Python313/python.exe'
    & $python -I -m pip download --disable-pip-version-check --only-binary=:all: --no-deps --require-hashes --dest $folder -r $pins
    if ($LASTEXITCODE -ne 0) { throw 'Could not install the pinned packages.' }
}
foreach ($package in $packages) {
    $path = Join-Path $folder $package.File
    if ($Action -eq 'Remove' -and !(Test-Path -LiteralPath $path)) { continue }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $package.SHA) {
        throw "Invalid digest for $($package.File)"
    }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($path)
    try {
        if (!($zip.Entries | Where-Object FullName -Like '*.dist-info/licenses/LICENSE')) {
            throw "Missing license in $($package.File)"
        }
    } finally { $zip.Dispose() }
    Write-Output "Verified $($package.File)"
}
if ($Action -eq 'Remove') {
    # Only the two verified artifacts of this release, never profiles or other versions.
    foreach ($package in $packages) {
        $path = Join-Path $folder $package.File
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    Write-Output "Removed extraction packages for $version"
}
