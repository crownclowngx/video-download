# 拾流 · 课程与视频下载器

拾流是一款面向课程、系列视频和讲座的桌面下载器。粘贴链接后，你可以先浏览目录，再决定保存哪几讲、需要哪些字幕和附件，以及如何命名文件、组织目录。常用链接可以存入资源库，已下载的文件可以从历史记录中找到。

[站点支持](#站点支持) · [未来规划](#未来规划) · [快速开始](#快速开始) · [技术栈与界面设计](#技术栈与界面设计) · [开发验证](#开发验证)

| 深色主题 · 选择分 P 和媒体规格 | 浅色主题 · 紧凑窗口 |
| --- | --- |
| [![深色主题下的哔哩哔哩内容选择器](design/screens/desktop-media.png)](design/screens/desktop-media.png) | [![浅色主题下的紧凑内容选择器](design/screens/desktop-compact.png)](design/screens/desktop-compact.png) |

以上为 Avalonia 桌面应用使用测试数据生成的截图。点击可查看原图。

## 订阅与整理课程

在「资源库 → 添加订阅」粘贴朋友分享的 Gitee、GitHub 文件链接或其他公开 HTTPS 清单地址。点「解析并预览」，核对来源、标题和条目后确认。发布者可直接把拾流导出的 [v1 清单](docs/subscriptions/fluids.json)放在公开网址，后续更新同一文件并保持清单和条目 ID 稳定。

[我的订阅](design/screens/subscriptions.png)集中管理更新。手动添加的订阅默认在启动时后台检查，发现新版本时资源库会亮点提示。点齿轮可复制发布地址、更换来源、设置自动更新或取消订阅。没有轻量版本信息时，默认需点击「下载并比较」。退订后仍能打开本地 JSON。

首次进入「资源库 → 推荐课程库」时，拾流通过内置 Git 获取 [Gitee 资源仓库](https://gitee.com/crownclowngx/download-resource/tree/master) 的目录。点击「下载清单」才获取所选 JSON，之后可离线阅读。推荐默认不在启动时联网。点「检查更新」刷新目录，点时钟查看历史版本。详见[推荐课程库](docs/subscriptions/recommended.md)。

SLMath 清单中，点击主题旁的「下载列表 → 综合」可预览或单独保存 `综合.md`，包含该主题的讲题、讲者、时长和资料链接。也可在大类上选择「综合」，按主题分别生成。文档由本地清单生成，无需访问 Vimeo。

选择 Vimeo 录像时，打开下载列表和加入队列都无需等待播放器。可直接设置整批画质上限，也可单独调整某一讲。排到该讲时才核对权限、画质和播放地址。需要提前确认时，点击「核对可用选项」或「逐项核对」。Vimeo 默认同时下载最多两讲，播放器一次解析一讲。

也可以「新建清单」或打开[流体力学示例](docs/subscriptions/fluids.json)。已有清单点「编辑」后，按 Ctrl+S 保存到原文件，资源库仍是一行。未完成的编辑自动暂存，重启后可以继续。需要独立文件时用「另存为」。详见[清单使用说明](docs/subscriptions/local-manifest-plan.md)。

## 站点支持

桌面端按站点适配下载入口。**通用网页解析尚未开放**，yt-dlp 支持的网站不会自动成为拾流的下载来源。

| 站点 | 接入方式 | 当前可以做什么 | 使用限制 |
| --- | --- | --- | --- |
| [哔哩哔哩](docs/bilibili/phase-b-verification.md) | 独立自研 | 选择投稿分 P、合集、系列、剧集、课程、互动视频路径、音频、歌单和已结束的直播回放 | 画质、音轨、附件和回放时段取决于站点返回结果与账号权限 |
| [网易云课堂](docs/study163-open163/verification.md) | 独立自研 | 展开普通课程，按课时选择视频，保存为 MP4 | 暂未接入已购课程列表、课件和字幕 |
| [网易公开课](docs/study163-open163/verification.md) | 独立自研 | 从单集链接定位课程，选择需要的分集，保存为 MP4 | 目前只支持分集视频，真实账号下的访问权限仍待验证 |
| [BIMSA](docs/bimsa/download-investigation.md) | 独立自研 | 粘贴[活动页](https://bimsa.net/activity/Modspaofvecbuncurcas/)选择综合 Markdown、视频和课件，也可粘贴[单讲](https://bimsa.net/bimsavideo.html?id=52716.mp4)或[课件](https://bimsa.net/doc/notes/52716.pdf)链接 | 访客访问公开 MP4、PDF、PPTX。仅排期的条目不可选，传输中断需确认重下 |
| [PIRSA](src/VideoDownload/Providers/Pirsa/) | 独立自研 | 粘贴[单讲页](https://pirsa.org/26100122)下载 MP4，粘贴[课件直链](https://pdf.pirsa.org/files/26100122.pdf)下载 PDF。两条链接可分行输入 | 仅支持公开单讲与 PDF，中断后需确认重下 |
| [YouTube](docs/media-extraction/progress.md) | yt-dlp 深度适配 | 识别观看页、短链、Shorts 和 PL、UU 播放列表，按画质上限选择视频并保存为 MP4 | 需要可校验的 H.264 视频轨和 AAC 音轨。单条已有成品实测，整表批量下载仍待完整在线验证 |
| [Vimeo](src/VideoDownload/Providers/Vimeo/) | 官网播放器 | 直接粘贴普通视频页、[播放器链接](https://player.vimeo.com/video/1200244983)，或在 SLMath 清单中勾选多讲。按画质上限选取明文 HLS，输出 MP4 | Windows 需 Edge WebView2。仅支持不带访问参数的单条编号。受限嵌入、密码、团队授权和整片来源不支持。真实课程已验证到音视频分段 |
| 其他网页 | yt-dlp 通用解析 | **暂无已开放站点** | 计划仅处理没有专属适配器认领的公开网页，默认使用访客身份 |

### 三种接入方式有什么区别

- **独立自研的站点**由拾流直接识别链接、读取目录、核对权限并获取媒体。使用哔哩哔哩、网易双站、BIMSA 和 PIRSA 无需安装 yt-dlp、Python 或 Node.js。网易双站支持 MP4 直链和未加密的合轨 HLS 点播（TS 分片）。
- **深度适配的站点**有专属的登录、目录和下载逻辑。以 YouTube 为例，yt-dlp 只负责解析列表和播放流。拾流负责定位当前视频、选轨、判重和下载，再由 FFmpeg 封装、FFprobe 校验。你只需选择内容和输出规格。
- **通用解析**计划为其他公开网页提供访客入口。已由专属适配器处理的链接，即使解析失败、权限不足或没有可用流，也不会转交通用入口。通用入口不会借用其他站点的账号。

具体开放范围以[桌面应用注册](src/VideoDownload/App.axaml.cs)为准。[站点验收记录](docs/media-extraction/site-matrix.md)分别列出哪些入口已解析、已提交任务、已实际生成文件。

## 未来规划

接下来重点扩展国内课程、培训和会议平台。下面列出候选方向和每项要先验证的使用场景，尚未确定发布日期。

| 方向 | 计划先解决的问题 | 当前进度 |
| --- | --- | --- |
| 中国大学 MOOC（爱课程） | 按学期、章节定位课程，先保存获准下载的讲义，再单独核对视频权限，避免重开时切到另一学期 | 已有[实施计划](docs/icourse163/implementation-plan.md)，待授权样本验证 |
| 更多国内慕课平台 | 以学堂在线等平台为候选，评估课程目录、课时视频、字幕和配套课件能否按章整理 | 候选调研 |
| 钉钉 | P0 群直播回放，P1 群文件与钉盘视频、会议云录制、闪记视频 | 四类适配器已完成[离线验收](docs/dingtalk/verification.md)，默认关闭。真实扫码、保存权限和播放流待验证。见[调研](docs/dingtalk/investigation.md)和[方案](docs/dingtalk/implementation-plan.md) |
| 腾讯系平台 | 先评估腾讯会议云录制的分享链接、访问范围和下载权限，再评估其他教学视频来源 | 候选调研 |
| BIMSA 学术讲座 | 将活动页加入课程清单 | 已支持手动编排本地清单，由活动页自动生成清单仍待评估 |
| 已支持的平台 | 补充网易课程附件和已购课程入口，继续验证 YouTube 大列表、账号切换与中断恢复 | 见[网易双站计划](docs/study163-open163/implementation-plan.md)和[解析进度](docs/media-extraction/progress.md) |

通用解析开放前，还需完善解析进程的网络隔离、嵌入页面深度和请求总量限制，再用不同来源验证成功下载与失败提示。需要独立登录、课程目录或特殊输出规则的平台，将继续采用专属适配。详见[多站点解析设计](docs/media-extraction/design.md)和[分阶段计划](docs/media-extraction/plan.md)。

## 快速开始

以下步骤以 **Windows x64** 为例。仅保存你有权下载的内容。能登录或在线播放并不代表拥有保存权限。

### 从源码启动

安装 .NET 10 SDK 后，在仓库根目录执行以下命令，首次构建需要联网还原 NuGet 依赖。

```powershell
dotnet build
dotnet run --project src/VideoDownload
```

也可以用 IDE 打开 [VideoDownload.slnx](VideoDownload.slnx)。

### Windows 便携版与外部工具

在仓库根目录运行 `pwsh -NoProfile -File tools/Publish.ps1`，生成 `output/releases/Shiliu-win-x64`。重复发布请用 `-Destination` 指定新目录。将整个目录复制到 Windows x64 电脑，运行 `VideoDownload.exe`。便携版包含 FFmpeg、FFprobe、Python、Node.js、yt-dlp 和 EJS。账号和任务按 Windows 用户独立保存。

**本地视频优化**　Video2X 是可选组件。首次打开「工具 → 视频优化」时，下载 6.4.0 命令行版 ZIP（约 197 MB），拖入安装区或选择已解压的目录。需要支持 Vulkan 的显卡。可按目录勾选课程并试优化 10 秒，确认后依次处理，默认保存原文件旁的 `-优化.mp4` 副本。升级时保留 `tools\video2x` 或继续使用自选目录。见[安装与验证](docs/video-optimization.md)。

打开「设置 → 外部工具」查看版本、目录和上次检查时间。FFmpeg 与解析工具分别选择目录，也可恢复自动查找。启动时和运行期间每天检查一次 PyPI，发现更新会在设置图标上显示圆点。点「安装更新」并确认后，拾流验证新版本，保留上一版供回滚。详见[工具目录、升级和回滚](docs/media-extraction/tools.md)。

**媒体工具**　指定目录需同时包含 `ffmpeg.exe` 和 `ffprobe.exe`。自动模式依次检查程序旁的 `tools/ffmpeg` 和 `%LOCALAPPDATA%\Shiliu\tools\8.1.2`。均缺失时，首次处理媒体会从 GitHub 下载固定版本并校验压缩包摘要。其他系统可从 PATH 查找工具。

### 从源码运行时安装解析工具

可直接选择便携版的 `tools/extraction` 目录。没有便携版时可沿用以下开发环境。

安装 Python 3.13、Node.js 24 和 PowerShell 7。当前实现按默认安装路径查找 `%LOCALAPPDATA%\Programs\Python\Python313\python.exe` 和 `%ProgramFiles%\nodejs\node.exe`。在仓库根目录执行以下命令，安装并验证[项目锁定的 yt-dlp 与 EJS 版本](src/VideoDownload/Infrastructure/Extraction/requirements.txt)。

```powershell
pwsh -NoProfile -File tools/Extraction.ps1 Install
pwsh -NoProfile -File tools/Extraction.ps1 Verify
```

### 第一次下载

1. **粘贴链接**。在「下载队列」粘贴链接并按 Enter。可用[网易云课堂普通课](https://study.163.com/course/introduction/1003050007.htm)或[网易公开课单集](https://open.163.com/newview/movie/free?pid=EHE4FVNHS&mid=YHE4FVNII)体验目录选择。也可一次粘贴多条链接或分享文案。
2. **选范围和规格**。在左侧勾选课时或分集，在右侧设置保存目录、画质和附件。可统一设置一组文件，也可单独调整。点「全部文件」预览保存路径。
3. **核对后入队**。点「加入队列」检查权限、重复任务、文件冲突与磁盘空间。部分内容受限时，可以先提交可用项。需要登录时按提示操作，返回后重新核对。
4. **查看和继续**。点任务名查看文件明细，暂停后点「继续」。能否复用已下载部分取决于站点和文件版本。完成后可在「历史记录」定位文件，常用链接可加入「资源库」。

### 批量下载技巧

**哔哩哔哩**　支持 BV、AV、EP、SS、MD、AU、AM、移动页和 b23.tv 短链。打开合集中的分 P 链接，可在「仅当前 P」「整条视频」「整个合集」之间切换。展开「更多媒体选项」可按实际候选选择编码、动态范围、帧率、音轨和码率。「逐项核对」可查看所选规格覆盖多少文件。

- 字幕按语言选择，支持 SRT、ASS 和原始 JSON。弹幕可保存 XML 或转换为 ASS。
- 可分别勾选封面、简介和视频信息，音频还可保存站点提供的 LRC 歌词。章节可独立保存，也可写入 MP4 或 MKV。
- 互动视频可沿选项展开并下载已进入路径的片段。回放仅支持当前账号可点播的场次与时段。

**YouTube**　纯列表链接默认选择整表，带列表的观看页默认只选当前视频。目录按需加载，每页最多 99 条，总计最多 10,000 条。默认选最佳可用画质，点「核对可用选项」可先看样本的画质上限。

- 同一列表默认同时核对 4 项，每个任务同时下载 2 个视频，每个视频最多并发请求 2 块。可在[下载设置](design/screens/parallel-dark.png)中分别调整，并设置全局限速。
- 已有相同规格的未完成任务时，回到队列点「继续」。即使目录或列表位置不同，默认也会跳过历史中仍能核对到本地成品的同规格视频。需要另存一份时，关闭「跳过已下载的同规格视频（含其他目录）」。

### 账号与本地数据

在「设置 → 全部站点与账号」管理登录。哔哩哔哩支持扫码，网易双站分别使用 WebView2 登录。YouTube 和 Vimeo 各自打开独立的 Edge 窗口，完成授权并返回目标官网后，关闭专用窗口即可触发身份复验。详见[网易登录验收](docs/study163-open163/verification.md)和 [YouTube 登录说明](docs/youtube/login.md)。

默认输出目录为用户目录下的 `Downloads/拾流`。Windows 将任务、设置和历史保存在 `%LOCALAPPDATA%\Shiliu\workspace.json`，持久登录会话按站点分开，用当前用户的 DPAPI 加密。暂存文件清理失败时，可在「设置 → 管理暂存文件」查看并重试。

## 技术栈与界面设计

| 部分 | 语言与工具 | 职责 |
| --- | --- | --- |
| 桌面应用 | C#、.NET 10、Avalonia 12、AXAML | 窗口、内容选择、下载队列、历史记录和本地资源库 |
| 界面样式 | Avalonia FluentTheme、JSON、SVG | 通过 [AXAML 样式](src/VideoDownload/App.axaml)、[主题与尺寸](design/tokens.json)和[图标资源](design/assets/)统一控件外观 |
| 站点与传输 | C#、HTTP、WebView2、Playwright | 站点账号、课程目录、并发下载、带宽控制和断点恢复 |
| 可选解析组件 | Python、yt-dlp、EJS、Node.js | 在独立进程中解析元数据和播放流，结果交给 C# 站点适配器 |
| 媒体处理 | FFmpeg、FFprobe | 对本地暂存文件进行封装与校验，通过后由队列发布成品 |
| 设计原型与开发工具 | HTML、CSS、JavaScript、PowerShell | 浏览器离线交互演示、解析工具安装与批量回归 |

桌面端使用单窗口，顶部固定「下载队列」「历史记录」「资源库」「工具」四项导航。深色主题以石墨灰为底，用青柠绿突出主要操作和下载进度。浅色主题以白色为底，主按钮改用深绿。列表通过对齐和细分隔线区分任务，暂停与异常同时提供文字或图标提示。

[设计语言](design/visual.md) · [公共组件](design/components.md) · [页面流程](design/flows.md) · [深浅色截图](design/screens/) · [验收用例](design/acceptance.md)

在本地浏览器打开[效果图册](design/gallery.html)或[交互原型](design/preview.html)，无需安装依赖。原型可模拟多条链接、勾选讲义、登录过期和重新授权。示例站点和模拟账号仅用于演示，实际下载范围见[站点支持](#站点支持)。

## 开发验证

全应用共用一个 [C# 工程](src/VideoDownload/VideoDownload.csproj)，由[启动入口](src/VideoDownload/App.axaml.cs)注册并注入依赖。[Core](src/VideoDownload/Core/) 管理选择、预检和队列，[Providers](src/VideoDownload/Providers/) 按站点组织识别、登录和下载策略，[Infrastructure](src/VideoDownload/Infrastructure/) 提供网络、暂存、解析与媒体工具，[UI](src/VideoDownload/UI/) 负责桌面交互。

开发前先读[工程开发模式](docs/development.md)。接入新站点时可对照[资源树与下载流程](docs/resource-tree.md)、[公共契约](docs/protocol-evolution.md)、[登录约定](docs/authentication.md)和 [B 站策略配置](docs/bilibili/phase-c-development.md)。

在仓库根目录执行依赖边界检查，以及站点与队列、公共协议、桌面交互和性能回归。

```powershell
dotnet build -c Release -p:CheckBoundaries=true
dotnet run --file tests/Regression.cs
dotnet run --file tests/Protocols.cs
dotnet run --file tests/QueueWorkspace.cs
dotnet run --file tests/Desktop.cs
dotnet run --file tests/Pirsa.cs -c Release
dotnet run --file tests/Manifests.cs -c Release
dotnet run --file tests/Publication.cs -c Release
dotnet run --file tests/Subscriptions.cs -c Release
dotnet run --file tests/PhaseC.cs
```

边界检查会分别编译 Core、加入基础设施后的代码、再加入桌面界面后的代码，三次均排除具体站点与启动入口。离线测试使用临时目录和固定响应。可将 `SHILIU_FFMPEG_DIR` 指向 FFmpeg 与 FFprobe 所在目录，工具缺失时部分媒体用例会跳过。吞吐和长批量测试见[性能验收记录](docs/bilibili/phase-c-verification.md)。

Windows 上备齐解析工具、Edge 和 FFmpeg 后，可运行分组验证脚本。默认执行离线回归，联网验证参数见[站点验收记录](docs/media-extraction/site-matrix.md)。

```powershell
pwsh -NoProfile -File tools/VerifyExtraction.ps1
```
