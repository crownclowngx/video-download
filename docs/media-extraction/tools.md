# 便携工具和解析器版本管理

在「设置 → 外部工具」管理 FFmpeg 和解析工具。两者各有「选择目录」「打开目录」「恢复自动查找」。解析器的「打开活动包」可定位当前使用的两个 wheel 文件。用户选择解析工具根目录，无需逐个指定程序。

## 目录和兼容范围

从仓库根目录执行以下命令。使用 PowerShell 7、.NET 10 SDK 和全新的目标目录。首次发布需要访问发行源。运行发布包不需要安装 PowerShell、Python、Node.js 或 .NET SDK。

~~~powershell
pwsh -NoProfile -File tools/Publish.ps1 -Destination output/releases/Shiliu-win-x64
~~~

| 位置 | 用途 |
| --- | --- |
| tools/ffmpeg | FFmpeg、FFprobe 8.1.2 和许可说明 |
| tools/extraction/python | Windows x64 嵌入版 Python 3.13.5 和标准库 |
| tools/extraction/node | Node.js 24.8.0 和许可文件 |
| tools/extraction/packages/2026.12.12-ejs0.9.0 | 发布基线 yt-dlp 及对应 EJS，许可保留在 wheel 内 |
| tools/extraction/manifest.json | 可读的发布清单。程序按内嵌锁校验运行时和基线 |
| %LOCALAPPDATA%\Shiliu\tools\updates\基线组合 | 自定义目录、活动版本、回滚目标、已退役安装和最后一次成功检查 |

程序优先用手动指定的解析目录，否则查找程序旁的 tools/extraction。程序旁没有此目录时沿用开发环境中的 Python、Node 和本地锁定包。已选目录损坏时显示错误，不静默换用其他程序。自定义目录应复制完整的 tools/extraction。运行时文件必须匹配内嵌的 [runtime.json](../../src/VideoDownload/Infrastructure/Extraction/runtime.json)，基线包匹配 [requirements.txt](../../src/VideoDownload/Infrastructure/Extraction/requirements.txt)。切换根目录会复验基线和当前活动包，不会清除更新。恢复自动查找只重置根目录。

运行时和 FFmpeg 的升级由发布维护者调整锁和来源，重新打包验证。脚本不向 Git 写入工具二进制。原有 Extraction.ps1 和 ExtractionRelease.cs 用于开发环境的基线安装与同版本副本验证。桌面实际选择以「外部工具」为准。

## 检查、安装和恢复

1. 应用启动及持续运行期间每 24 小时检查 PyPI，复用 24 小时内成功的查询结果。检查只请求项目元数据，不传账号、地址或任务。手动「检查更新」可立即刷新。设置图标上的圆点表示有可用更新。「发行说明」打开 yt-dlp 上游发布页。
2. 只提供 yt-dlp 稳定版及它明确要求的 EJS 组合。确认安装后重新查询官方版本和 SHA-256，拒绝变更的版本、已撤回包、非预期主机、重定向或不兼容的文件。更新以 HTTPS 上的 PyPI 元数据为信任来源，未额外验证独立发布签名。
3. 下载到用户目录下的独立安装，核对摘要、包名、版本、仓库和许可。用实际 Python、Node、提取器注册表及固定响应握手，再通过未登录的候选解析器验证 YouTube 公开样本的独立视频和音频轨道。网络受限、样本失效、校验失败或取消时保持原指针。离线仍可使用现有解析器和回滚功能。
4. 通过后原子保存活动版本及上一版本。每次解析独立固定工具组合，已启动的进程继续使用原目录。回滚前重新离线验收目标。清理仅处理本应用登记为退役的安装，保留基线、当前、上一版、在途和未知文件。使用中的旧版可稍后重试清理。
5. 复制整个应用目录到新电脑时携带发布基线。后续更新、用户配置和账号均留在原电脑当前用户目录，程序目录可只读。工具管理不修改 Core、工作区快照、队列、身份、下载断点或成品。

## 验证

~~~powershell
dotnet build -c Release -p:CheckBoundaries=true
pwsh -NoProfile -File tools/VerifyExtraction.ps1
dotnet run --file tests/ToolUpdates.cs -c Release -- output/releases/Shiliu-win-x64/tools/extraction
dotnet run --file tests/ToolUpdates.cs -c Release -- output/releases/Shiliu-win-x64/tools/extraction --online --public
~~~

前一个 ToolUpdates 命令在临时目录中用内存构造的模拟版本检查连续升级、失败与取消、回滚、在途保护和退役清理。最后一项联网查询 PyPI 并以访客身份验证真实公开样本，不切换本机安装。桌面交互见 [Q10 和 Q11](../../design/acceptance.md)。
