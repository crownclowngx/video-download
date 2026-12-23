#Requires -Version 7.0
[CmdletBinding()]
param([switch]$Public, [switch]$Signed)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$results = [System.Collections.Generic.List[object]]::new()
function Invoke-ExtractionCheck {
    param([string]$Name, [string]$Program, [string[]]$Arguments, [switch]$RequirePass)
    Write-Host "正在核对 $Name"
    $lines = @(& $Program @Arguments 2>&1)
    $code = $LASTEXITCODE
    $passes = @($lines | Where-Object { $_ -match '^PASS\b' }).Count
    $skips = @($lines | Where-Object { $_ -match '^SKIP\b' }).Count
    $state = if ($code -ne 0) { '失败' } elseif ($skips -or ($RequirePass -and !$passes)) { '未完整验证' } else { '通过' }
    $results.Add([pscustomobject]@{ Check=$Name; State=$state; Pass=$passes; Skip=$skips; Exit=$code })
    # 不转储子进程输出，失败时可按项目名单独运行检查。
    if ($state -ne '通过') { Write-Warning "$Name $state" }
}

function Invoke-SiteFixture {
    param([string]$Name, [string]$Mode)
    $options = @('run','--file',"tests/$Name.cs",'-c','Release')
    if ($Mode) { $options += @('--',$Mode) }
    Invoke-ExtractionCheck "$Name $Mode".Trim() 'dotnet' $options -RequirePass
}

Push-Location -LiteralPath $root
try {
    Invoke-ExtractionCheck 'Release + CheckBoundaries' 'dotnet' @('build','-c','Release','-p:CheckBoundaries=true')
    if ($results[0].Exit -ne 0) { throw '边界构建失败。请先运行 dotnet build -c Release -p:CheckBoundaries=true' }
    Invoke-ExtractionCheck '工具摘要' 'pwsh' @('-NoProfile','-File','tools/Extraction.ps1','Verify')
    Invoke-ExtractionCheck '元数据隔离' 'python' @('-I','-B','-S','tests/youtube/metadata_fixture.py') -RequirePass
    Invoke-SiteFixture 'Extraction' '--probe'
    foreach ($test in 'InputRouting','Extraction','Protocols','QueueWorkspace','Regression','NetEase','Bimsa','Pirsa','PhaseC','Desktop',
             'ExternalLogin','WebLogin','YouTube','Vimeo','GenericMedia','ExtractionRelease','ToolUpdates') {
        Invoke-SiteFixture $test
    }
    Invoke-SiteFixture 'YouTubePhase0' 'offline'
    Invoke-SiteFixture 'YouTubeLogin' '--offline'
    Invoke-SiteFixture 'YouTubeLogin' '--browser'
    if ($Public) {
        Invoke-SiteFixture 'BimsaPublic'
        Invoke-SiteFixture 'PirsaPublic'
        Invoke-SiteFixture 'Extraction' '--public'
        Invoke-SiteFixture 'YouTubePlaylist' '--public'
        Invoke-SiteFixture 'YouTube' '--public'
    } else { Write-Host '未选择访客联网验证' }
    if ($Signed) {
        Invoke-SiteFixture 'YouTubeLogin' '--check'
        Invoke-SiteFixture 'YouTubePlaylist' '--signed'
    } else { Write-Host '未选择已授权账号联网验证' }
    $results | Format-Table -AutoSize
    if ($results | Where-Object State -ne '通过') { throw '部分检查失败或未完整验证。' }
}
finally { Pop-Location }
