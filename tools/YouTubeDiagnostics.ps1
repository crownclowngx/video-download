#Requires -Version 7.0
<#
只读本机登录诊断及上期文件，不打开账号、工作区或浏览器数据。
默认展示最近 40 行。-IssuesOnly 筛选异常和恢复决策，-PassThru 输出对象供进一步分析。
#>
[CmdletBinding()]
param(
    [string]$Path = (Join-Path $env:LOCALAPPDATA 'Shiliu/youtube-login.jsonl'),
    [ValidateRange(1, 100000)][int]$Last = 40,
    [switch]$IssuesOnly,
    [switch]$PassThru
)

$ErrorActionPreference = 'Stop'
$login = $verified = $null
$skipped = 0
$opened = 0
$files = @("$Path.previous", $Path) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
if (!$files) { throw '没有找到 YouTube 登录诊断记录。' }

function Get-ElapsedText($Now, $From) {
    if ($null -ne $From -and $Now -ge $From) {
        $span = $Now - $From
        '{0:00}:{1:00}:{2:00}' -f [math]::Floor($span.TotalHours), $span.Minutes, $span.Seconds
    }
}

$rows = foreach ($file in $files) {
    foreach ($line in (Get-Content -LiteralPath $file -Encoding utf8)) {
        try {
            $event = ConvertFrom-Json -InputObject $line
            if (!$event.utc -or !$event.reason) { $skipped++; continue }
            $time = ([datetimeoffset]$event.utc).ToUniversalTime()
        } catch { $skipped++; continue }
        if ($event.reason -eq 'StoreOpened') { $opened++ }
        if ($event.reason -in 'Logout', 'SignedOut', 'LocalExpired', 'RestoreFailed', 'Missing') {
            $login = $verified = $null
        }
        if ($event.reason -eq 'LoggedIn') { $login = $time }
        $gap = Get-ElapsedText $time $verified
        if ($event.reason -in 'Verified', 'Rotated') { $verified = $time }
        if ($IssuesOnly -and $event.reason -in 'StoreOpened', 'Restored', 'Missing', 'SnapshotSaved',
            'LoggedIn', 'Verified', 'Rotated', 'VerificationReused', 'Extracted', 'Logout', 'RecoveryBound',
            'RefreshStarted', 'RefreshSaved') { continue }
        [pscustomobject]@{
            Local = $time.ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss')
            Request = if ($null -ne $event.sequence) { "$opened.$($event.sequence)" }
            Operation = $event.operation
            Stage = $event.stage
            Access = $event.access
            Reason = $event.reason
            SinceLogin = Get-ElapsedText $time $login
            SinceCheck = $gap
            Mode = $event.mode
            Attempt = $event.attempt
            Http = $event.http
            ElapsedMs = $event.elapsedMs
            Count = $event.count
            Persistent = $event.persistent
            MinMinutes = $event.minMinutes
            MaxMinutes = $event.maxMinutes
            Updates = $event.updates
            Added = $event.added
            ValueChanged = $event.valueChanged
            ExpiryOnly = $event.expiryOnly
            Removed = $event.removed
        }
    }
}
if ($skipped) { Write-Warning "已跳过 $skipped 行不完整记录。" }
$recent = $rows | Select-Object -Last $Last
if ($PassThru) { $recent }
else { $recent | Format-Table Local,Request,Operation,Stage,Access,Reason,SinceLogin,SinceCheck,Mode -AutoSize }
