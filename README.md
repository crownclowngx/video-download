# 拾流 · 通用课程下载器

「拾流」是暂用名。桌面应用使用 C#、.NET 10 和 Avalonia。支持哔哩哔哩、网易云课堂普通课程、网易公开课分集和 YouTube 单条点播与播放列表，提供下载队列、历史记录和本地资源库。

## 运行桌面应用

安装 .NET 10 SDK 后，在仓库根目录执行以下命令。

```powershell
dotnet build
dotnet run --project src/VideoDownload
```

也可用 IDE 打开 [VideoDownload.slnx](VideoDownload.slnx)。开发前请阅读 [工程开发模式](docs/development.md)。

## 首次下载

网易课程可粘贴[云课堂普通课](https://study.163.com/course/introduction/1003050007.htm)或[网易公开课单集](https://open.163.com/newview/movie/free?pid=EHE4FVNHS&mid=YHE4FVNII)。支持视频 MP4 与明文合轨 TS 点播。登录从「设置 → 全部站点与账号」进入，Windows 需 WebView2 运行时。两站各自保存有效会话，公开课读取目录时也使用本站登录状态。真实授权待验项见[登录审核和下载验收](docs/study163-open163/verification.md)。

### 哔哩哔哩

1. 在下载队列粘贴 B 站投稿、剧集、课程、合集、系列、音频、专辑、歌单或已结束的回放链接，按 Enter。支持 BV、AV、EP、SS、MD、AU、AM、指定分 P、移动页和 b23.tv 短链。可批量贴入链接或分享文案。成功项按顺序选择，失败项可以单独重试。
2. 在左侧切换范围或勾选具体文件，在右侧设置保存目录、媒体规格和附件格式。可按组设置，也可调整单个文件。打开「更多媒体选项」可按站点实际候选选择编码、动态范围、帧率、音轨和码率。通过「逐项核对」查看批量规格覆盖数量，或点「全部文件」检查保存路径。部分文件受限时可先提交可用项。
3. 访客可直接下载公开内容。如需验证账号，在选择页或设置中按站点提示登录。登录后保留选择，重新检查权限与规格。仅下载有权访问和保存的内容。
4. 在队列中查看进度。暂停后能否接着写取决于站点与服务器响应。遇到版本变化等无法验证的情况，程序会请求确认重下。完成后从历史记录查看结果。资源库可保存和重新打开来源链接，远程订阅和交换格式仍待设计。

字幕可选 SRT、ASS 或原始 JSON，按语言分别勾选。弹幕支持站点当前返回的 XML 池或转换后的 ASS。封面、简介、章节和视频信息可各自勾选和预览。站点提供章节时，可选择保存独立文件或将章节写入 MP4、MKV。

互动视频可展开选项，在「下载此路径的片段」一行选中已进入路径。音频可单独保存站点提供的 LRC 歌词。回放只接受当前身份可点播的场次与时段，站点返回明文 HLS 时按播放列表下载并校验分片。具体入口、覆盖范围和实测结果见 [阶段 B 验收记录](docs/bilibili/phase-b-verification.md)。

「设置」可调整同时运行的任务数和全局下载限速。长视频满足范围请求和版本校验条件时会自动分块，已完成块可在重启后复用。合并和校验共用一个处理槽。清理失败的暂存项可在「设置 → 管理暂存文件」查看并重试。

在队列点任务名或「…」查看文件明细。按保存目录展开文件，点「定位当前」跳到正在下载的文件，点文件旁的文件夹按钮打开所在目录。历史记录也可查看同一棵目录树。

Windows x64 自动查找 `VideoDownload.exe` 同级的 `tool\ffmpeg.exe` 和 `tool\ffprobe.exe`。也可以在「设置 → FFmpeg 工具目录」选择同时包含两个程序的目录，手动选择优先。自动模式下没有随包工具时使用 `%LOCALAPPDATA%\Shiliu\tools\8.1.2`，缺失时首次下载媒体会从 GitHub 下载固定版本并校验压缩包摘要。其他系统可回退到 PATH。

默认输出在用户目录下的 `Downloads/拾流`。Windows 将任务、设置和历史保存在 `%LOCALAPPDATA%\Shiliu\workspace.json`，使用当前用户的 DPAPI 单独保护登录会话。其他系统仅保留本次进程的登录状态。

## 开发验证

在 Windows 上备齐以下解析工具、Edge 和 FFmpeg 后，运行 `pwsh -NoProfile -File tools/VerifyExtraction.ps1` 批量复核边界和离线回归。联网参数和验证范围见[站点矩阵](docs/media-extraction/site-matrix.md)。

YouTube 单条支持观看页、短链和 Shorts。请仅保存有权下载的内容。在 Windows x64 安装 Python 3.13 和 Node 24 后，用 PowerShell 7 执行 `./tools/Extraction.ps1 Install` 和 `./tools/Extraction.ps1 Verify`。解析工具使用项目锁定的版本。粘贴链接后可选择实际可用的画质上限和 MP4，拾流下载独立 H.264 与 AAC 轨道并封装。缺少可验证的播放轨时停止。其他站点不需要这套解析工具。

YouTube 和 Vimeo 的网页登录从设置打开各自独立的 Edge 窗口。使用 Google 授权时，请等浏览器返回目标网站后再关闭本次专用窗口，拾流随即复验身份。会话经 Windows 当前用户加密保存，退出会清除本机授权。见[登录与验证范围](docs/youtube/login.md)。可识别 PL、UU 播放列表。纯列表默认整表，观看页附带此类列表时默认只选当前项。按需展开，每页最多 99 条，最多 10000 条。Vimeo 媒体下载与通用访客兜底尚未开放。详见[站点与证据](docs/media-extraction/site-matrix.md)、[实施进度](docs/media-extraction/progress.md)和[详细设计](docs/media-extraction/design.md)。

打开 YouTube 列表先显示标题和选项。默认采用最佳可用画质，点「核对可用选项」可以查看样本的画质上限。提交时仅核对需要新增的文件。同一任务默认并发下载 2 个视频，每个视频最多同时请求 2 块，列表预检同时核对 4 项。可在[设置](design/gallery.html#parallel)分别调整，仍受共享连接和网速限制。

如果已有相同规格的任务，直接在队列点「继续」。默认跳过历史中仍能找到的同规格视频，即使保存目录或列表位置不同。需要再存一份时，在设置中取消「跳过已下载的同规格视频」。删除任务或历史记录后不再据此判重。

以下 .NET 10 单文件程序引用同一个应用工程。测试使用独立临时目录、固定站点响应和无窗口的 Avalonia 桌面环境，无需登录。首次还原 NuGet 依赖需要联网。

加上 `-p:CheckBoundaries=true` 会分别编译 Core、Core 加基础设施、再加窗口与 UI。前两次只引用 .NET 基础库，三次都排除站点和启动入口。检查产物仅写入 obj。

测试实际媒体封装时可将 `SHILIU_FFMPEG_DIR` 指向 FFmpeg 与 FFprobe 所在目录。存在已安装的 Windows 工具缓存时自动使用该目录。工具缺失时回归会标记媒体工具用例为跳过。

```powershell
dotnet build -c Release -p:CheckBoundaries=true
dotnet run --file tests/Regression.cs
dotnet run --file tests/Protocols.cs
dotnet run --file tests/Desktop.cs
dotnet run --file tests/PhaseC.cs
```

站点在注册时组合下载策略，见 [B 站策略配置](docs/bilibili/phase-c-development.md#阶段-c1-站点策略配置)。调度限速、目录基准、本地 HTTP 吞吐、批量长测和访客实测的复现方法见 [阶段 C 验收记录](docs/bilibili/phase-c-verification.md)。

## 体验设计原型

**[效果图册](design/gallery.html)　·　[交互原型](design/preview.html)　·　[设计与开发指南](design/README.md)**

本地用桌面浏览器打开 HTML 即可，无需安装依赖。代码托管网站若只显示 HTML 源码，可直接查看 [PNG 原图](design/screens/)。

![下载队列](design/screens/queue.png)

## 离线原型的体验步骤

1. 在下载队列点「示例 → 哔哩哔哩 · 合集与分 P」。依次点「仅当前 P」「整条视频」「整个合集」，文件数从 3 变成 7 再变成 17。
2. 在资源库进入「SLMath → 2025 → 图与网络中的谱方法」，选择 01、02、05，对比「下载所选」和「仅下载讲义」。
3. 在队列点「示例 → 多条链接」，按站点补登录。也可在上一步选择三场报告，点「加入队列 → 先下载 3 个文件」，预览只提交公开讲义的结果。
4. 在「设置 → 全部站点与账号」模拟下载中登录过期。在队列里点「重新登录」，尝试超时、重试和成功。刷新页面可复位。

以上步骤仅适用于离线原型。原型不会向外部平台提交信息。桌面应用直接处理用户输入的真实链接，不包含示例数据或模拟账号。

## 开发时查阅

| 要完成的工作 | 入口 |
| --- | --- |
| 还原页面与状态 | [29 张效果图及复现说明](design/gallery.html) · [页面流程](design/flows.md) |
| 设置全局主题 | [设计语言](design/visual.md) · [颜色和尺寸](design/tokens.json) · [矢量资源](design/assets/) |
| 实现公共控件 | [组件及 Avalonia 映射](design/components.md) |
| 设计公共解析、选择和下载流程 | [通用资源树与下载流程边界](docs/resource-tree.md) |
| 配置文件类型、分页、批量与单文件输出 | [通用下载契约](docs/protocol-evolution.md) |
| 接入站点登录 | [通用登录能力与站点策略](docs/authentication.md) · [账号交互](design/accounts.md) |
| 新增平台、资源类型或登录方式 | [资源选择规则](design/flows.md) · [站点登录](design/accounts.md) |
| 开发 B 站下载适配器 | [阶段 B 实施计划](docs/bilibili/phase-b-implementation-plan.md) · [阶段 B 验收记录](docs/bilibili/phase-b-verification.md) · [阶段 A 实施计划](docs/bilibili/phase-a-implementation-plan.md) · [阶段 A 验收记录](docs/bilibili/phase-a-verification.md) · [首版与阶段 0 记录](docs/bilibili/bilibili-download-adapter.md) |
| 开发高级下载与性能优化 | [阶段 C 实施计划](docs/bilibili/phase-c-implementation-plan.md) · [阶段 C 开发文档](docs/bilibili/phase-c-development.md) · [阶段 C 验收记录](docs/bilibili/phase-c-verification.md) |
| 规划中国大学 MOOC 适配 | [实施计划与 Core 改动范围（待开发）](docs/icourse163/implementation-plan.md) |
| 网易云课堂与网易公开课适配 | [登录组装与验收记录](docs/study163-open163/verification.md) · [官方网页登录方案](docs/study163-open163/login-plan.md) · [双站实施计划](docs/study163-open163/implementation-plan.md) |
| 核对改动 | [验收用例](design/acceptance.md) |
