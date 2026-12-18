# YouTube 阶段 0 验证

[工程开发模式](../development.md) · [C# 实验入口](../../tests/YouTubePhase0.cs) · [解析进程](../../tests/youtube/resolve.py)

本次只验证 Windows 上的专用浏览器会话、公开短片的分轨传输和本地封装。实验未注册到应用，不修改账号、选择器、工作区或队列契约。每条命令都启动独立的 C# 进程，联网时再启动一次独立的 Python 进程。

## 组件分工

- 使用 Firefox 独立配置，由用户在官网完成 Google 验证。配置保存在 `%LOCALAPPDATA%\Shiliu\youtube-phase0\profile`，关闭窗口仍会保留。不要在此配置中导入日常浏览器资料、保存密码或登录其他网站。
- 只有显式指定 `session` 才使用 yt-dlp 的内置浏览器会话支持。该能力可读取整个专用配置中的 Cookie，包括 Google 会话。应用不导出 Cookie 文件。此实验依赖 Firefox 自身的本地存储，尚未实现应用凭据保险库。退出时可在专用窗口退出 Google 账号并清除该配置的网站数据。
- 检查身份时只根据 YouTube 页面返回的 `LOGGED_IN` 判断。字段缺失或矛盾时给出“无法判断”。该字段属于网页实现细节。它不能证明当前账号与上次相同，也无法证明任意受限资源的权限。带身份的样本在同一解析进程内先复验，访客不能继续。
- Python 适配层调用 [yt-dlp](https://github.com/yt-dlp/yt-dlp) 的 `extract_info(download=False)`，关闭媒体下载、缓存、第三方插件和远程脚本下载。签名链接仅通过重定向管道传入 C#。不要把解析进程的标准输出重定向到文件或终端。
- C# 仅接受指定测试片的独立 HTTPS H.264 视频轨和 AAC 音轨，限制时长和长度，排除已标记的 DRM、整片以及不支持的协议。每段 128 KiB，严格检查 206、Content-Range 和长度。媒体请求禁用 Cookie 及重定向，只允许 googlevideo.com 子域。解析请求不占用下载预算，媒体正文走现有 Bandwidth。
- 显式映射两条本地输入，复用 MediaTools 的 FFmpeg 和 FFprobe。暂存与成品在实验结束时清理。离线实验使用 FFmpeg 生成素材并模拟 Range 响应，候选中含有整片和 DRM 干扰项。

## 复现

在仓库根目录使用 PowerShell。已验证环境为 .NET 10、Python 3.13、Node 24、FFmpeg 和 FFprobe 8.1.2。使用已有媒体工具时可以设置 `SHILIU_FFMPEG_DIR`。首次配置时在空的工具目录安装锁定依赖，已配置的机器可跳过。

```powershell
$tools = "$env:LOCALAPPDATA\Shiliu\tools\youtube-probe"
python -m pip install --require-hashes --only-binary=:all: --no-deps --target "$tools\python" -r tests/youtube/requirements.txt
# 已有 Firefox 可直接指定其路径，默认使用 $tools\core\firefox.exe
# $env:SHILIU_FIREFOX = 'C:\Program Files\Mozilla Firefox\firefox.exe'
```

```powershell
dotnet run --file tests/YouTubePhase0.cs -- offline
dotnet run --file tests/YouTubePhase0.cs -- check guest
dotnet run --file tests/YouTubePhase0.cs -- sample guest
dotnet run --file tests/YouTubePhase0.cs -- login
# 在专用窗口登录 YouTube，确认头像并关闭整个专用浏览器
dotnet run --file tests/YouTubePhase0.cs -- check session
dotnet run --file tests/YouTubePhase0.cs -- login
# 核对重启后仍为预期账号，关闭专用浏览器
dotnet run --file tests/YouTubePhase0.cs -- check session
dotnet run --file tests/YouTubePhase0.cs -- sample session
```

只使用 [youtube-dl 测试短片](https://www.youtube.com/watch?v=DTi8wZ1a1TA)。登录实验存在[上游提示的账号风险](https://github.com/yt-dlp/yt-dlp/wiki/Extractors)，只在本人同意时执行。浏览器或解析器重启与 Windows 重启、长期有效性需要分别验证。

## 后续接入

首版继续由 C# 实现 ISite、IAuthProvider、候选筛选、断点、进度与发布。解析器保持进程隔离，输出字段由我方定义，UI 不依赖上游 JSON。按版本单独存放解析工具和 [EJS](https://github.com/yt-dlp/yt-dlp/wiki/EJS)，与账号目录分离。升级时核验包摘要，跑离线样本、访客和授权回归后切换版本，保留上一版。阶段 0 只实现了版本锁和测试，没有自动更新。

进入队列前还需验证签名过期、换号、地址重定向、较长视频、断点版本、网络重试和其他编码。此样本没有覆盖 HLS 清单、MPD 分片与 SABR。

## 2026-12-18 本机验证

| 场景 | 实测结果 |
| --- | --- |
| 离线 3 秒素材 | 360p 视频 6 段、音频 1 段。成品 690392 字节，通过 FFprobe |
| 访客身份对照 | 服务端返回未登录。没有专用浏览器配置时，session 模式明确停止 |
| 访客公开测试片，重复两次 | 10 秒 1080p H.264 视频 399994 字节，4 段。AAC 音频 161593 字节，2 段。两次 MP4 均为 565499 字节，通过 FFprobe |
| 首次 Google 登录后关闭专用 Firefox | 新进程请求 YouTube，服务端明确返回已登录 |
| 重开同一专用配置 | 用户确认仍为原账号。独立进程在浏览器运行期间和退出后均复验通过 |
| 带会话解析同一公开短片 | 同一解析进程先复验登录，再解析。C# 传输视频 4 段、音频 2 段，1080p MP4 为 565499 字节，通过 FFprobe |
| 工程回归 | Release 边界检查、Protocols、Regression、Desktop 通过 |

本次使用独立解压的 Firefox 162.0.1（安装包与主程序的 Mozilla 签名均通过），未更改默认浏览器。第二次退出时 Firefox 输出了 VideoBridge IPC 关闭告警，随后服务端身份复验通过。没有重启 Windows，没有测试长期保活或仅登录可看的素材。访客和登录态都能解析此片，不能用它证明私有视频的下载权限。
