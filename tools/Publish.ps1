#Requires -Version 7.0
[CmdletBinding()]
param([string]$Destination = (Join-Path $PSScriptRoot '../output/releases/Shiliu-win-x64'))

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'src/VideoDownload'
$cache = Join-Path $root 'output/releases/.tool-build'
$Destination = [IO.Path]::GetFullPath($Destination)
$tools = Join-Path $Destination 'tools'
$extract = Join-Path $tools 'extraction'
$media = Join-Path $tools 'ffmpeg'
$local = Join-Path $env:LOCALAPPDATA 'Shiliu/tools'
if (Test-Path -LiteralPath $tools) { throw '目标已有工具目录。请指定新的发布目录，避免覆盖自定义工具。' }

function Confirm-Digest([string]$Path, [string]$Hash) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash) { throw "摘要不符 $Path" }
}
function Get-VerifiedFile([string]$Name, [string]$Url, [string]$Hash, [string]$Existing) {
    $file = Join-Path $cache $Name
    if ($Existing -and (Test-Path -LiteralPath $Existing) -and (Get-FileHash -LiteralPath $Existing).Hash -eq $Hash) {
        return $Existing
    }
    if (!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $Hash) {
        Invoke-WebRequest -Uri $Url -OutFile $file -TimeoutSec 300
    }
    Confirm-Digest $file $Hash
    return $file
}

New-Item -ItemType Directory -Force $cache | Out-Null
dotnet publish "$source/VideoDownload.csproj" -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $Destination
if ($LASTEXITCODE) { throw '应用发布失败' }
New-Item -ItemType Directory -Force $media,"$extract/node" | Out-Null
$python = Get-VerifiedFile 'python-3.13.5-embed-amd64.zip' 'https://www.python.org/ftp/python/3.13.5/python-3.13.5-embed-amd64.zip' '7D2650FD9D1B9D002D4A315D5F354247FD6A44F30517C7EF577B08F57A0FB6D9'
Expand-Archive -LiteralPath $python -DestinationPath "$extract/python"
$runtime = Get-Content -Raw "$source/Infrastructure/Extraction/runtime.json" | ConvertFrom-Json -AsHashtable
$node = Get-VerifiedFile 'node.exe' 'https://nodejs.org/dist/v24.8.0/win-x64/node.exe' $runtime['node/node.exe'] "$env:ProgramFiles/nodejs/node.exe"
Copy-Item -LiteralPath $node -Destination "$extract/node/node.exe"
$license = Get-VerifiedFile 'LICENSE' 'https://raw.githubusercontent.com/nodejs/node/v24.8.0/LICENSE' '537308465103A306D0E3EECF42632B4FF1B48AAAEC044E9FC10A78C81FD00B34'
Copy-Item -LiteralPath $license -Destination "$extract/node/LICENSE"
foreach ($path in $runtime.Keys) { Confirm-Digest "$extract/$path" $runtime[$path] }

$pins = foreach ($line in Get-Content "$source/Infrastructure/Extraction/requirements.txt") {
    if ($line -notmatch '^([\w-]+)==([\d.]+) --hash=sha256:([a-f0-9]{64})$') { throw '无效版本锁' }
    [ordered]@{ name=$Matches[1]; version=$Matches[2]; sha256=$Matches[3] }
}
$bundle = $pins[0].version + '-ejs' + $pins[1].version
New-Item -ItemType Directory -Force "$extract/packages/$bundle" | Out-Null
foreach ($pin in $pins) {
    $name = $pin.name.Replace('-', '_') + '-' + $pin.version + '-py3-none-any.whl'
    $wheel = "$local/extraction/$bundle/$name"
    if (!(Test-Path -LiteralPath $wheel)) {
        $info = Invoke-RestMethod "https://pypi.org/pypi/$($pin.name)/$($pin.version)/json"
        $url = ($info.urls | Where-Object filename -EQ $name).url
        if ($url -notlike 'https://files.pythonhosted.org/packages/*') { throw '未找到发行包' }
        $wheel = Get-VerifiedFile $name $url $pin.sha256
    }
    Copy-Item -LiteralPath $wheel -Destination "$extract/packages/$bundle"
    Confirm-Digest "$extract/packages/$bundle/$name" $pin.sha256
}
[ordered]@{ platform='win-x64'; protocol=1; python='3.13.5'; node='24.8.0'; source='https://pypi.org'; packages=$pins } |
    ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 "$extract/manifest.json"

$ff = @{ ffmpeg='1326DDE4C84FF1F96FE6B8916C5BED29E163E9B5DCCF995F6F3DB069D143EC5E'; ffprobe='B49CCC7C6547B141AD5A2F6EC69CC04323D7133D7704D70B331B904C63EECB07' }
foreach ($name in $ff.Keys) {
    $binary = "$local/8.1.2/$name.exe"
    if (!(Test-Path -LiteralPath $binary) -or (Get-FileHash $binary).Hash -ne $ff[$name]) {
        $archive = Get-VerifiedFile 'ffmpeg.zip' 'https://github.com/GyanD/codexffmpeg/releases/download/8.1.2/ffmpeg-8.1.2-essentials_build.zip' 'db580001caa24ac104c8cb856cd113a87b0a443f7bdf47d8c12b1d740584a2ec'
        $zip = [IO.Compression.ZipFile]::OpenRead($archive)
        try {
            $entry = $zip.Entries | Where-Object FullName -Like "*/bin/$name.exe"
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,"$media/$name.exe")
        } finally { $zip.Dispose() }
    } else { Copy-Item -LiteralPath $binary -Destination $media }
    Confirm-Digest "$media/$name.exe" $ff[$name]
}
$gpl = Get-VerifiedFile 'COPYING.GPLv3' 'https://raw.githubusercontent.com/FFmpeg/FFmpeg/n8.1.2/COPYING.GPLv3' '8CEB4B9EE5ADEDDE47B31E975C1D90C73AD27B6B165A1DCD80C7C545EB65B903'
Copy-Item -LiteralPath $gpl -Destination $media
'FFmpeg 8.1.2 essentials build (Gyan), https://github.com/GyanD/codexffmpeg/releases/tag/8.1.2', 'https://github.com/FFmpeg/FFmpeg/tree/n8.1.2' | Set-Content "$media/SOURCE.txt"
# Video2X 使用随包动态库，保持模型目录相对路径，避免与独立 FFmpeg 混用。
$v2x = Join-Path $tools 'video2x'
$sourceUrl = 'https://github.com/k4yt3x/video2x/releases/download/6.4.0/video2x-windows-amd64.zip'
$archiveHash = '0337B6DCAE2BAD2FD13E43FBDB73EF728D2F6289F37CC3617E87AC3A1A5CF793'
$bundleFile = Get-VerifiedFile 'video2x-full.zip' $sourceUrl $archiveHash
Expand-Archive -LiteralPath $bundleFile -DestinationPath $v2x
$license = Get-VerifiedFile 'video2x-LICENSE' 'https://raw.githubusercontent.com/k4yt3x/video2x/6.4.0/LICENSE' '0D96A4FF68AD6D4B6F1F30F713B18D5184912BA8DD389F86AA7710DB079ABCB0'
Copy-Item -LiteralPath $license -Destination "$v2x/LICENSE"
$required = @('video2x.exe','libvideo2x.dll','ncnn.dll','avcodec-61.dll','librealcugan-ncnn-vulkan.dll','librealesrgan-ncnn-vulkan.dll')
$models = @('realesrgan/realesrgan-plus-x4')
foreach ($scale in 2,3,4) {
    $models += "realesrgan/realesr-animevideov3-x$scale", "realcugan/models-se/up${scale}x-no-denoise"
}
foreach ($stem in $models) { $required += "models/$stem.bin", "models/$stem.param" }
foreach ($item in $required) {
    if ((Get-Item -LiteralPath "$v2x/$item").Length -le 0) { throw "Video2X 文件为空 $item" }
}
Copy-Item -LiteralPath "$root/docs/video-optimization.md" -Destination "$Destination/视频优化说明.md"
[ordered]@{ version='6.4.0'; platform='win-x64'; archive=$sourceUrl; sha256=$archiveHash; source='https://github.com/k4yt3x/video2x/tree/6.4.0' } |
    ConvertTo-Json | Set-Content -Encoding utf8 "$v2x/manifest.json"
Write-Output "发布完成 $Destination"
