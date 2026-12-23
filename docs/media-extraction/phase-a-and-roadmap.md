# 拾流多站点接入 · 阶段 A 交付与完整路线图

2026-12-18　·　Windows x64　·　[详细设计](design.md)　·　[开发清单和验收矩阵](plan.md)　·　[阶段 0 记录](../youtube/phase-0.md)

## 1. 当前能做什么

阶段 A 交付了两项可以独立验证的能力。第一项是按入口角色分配输入，已有 B 站和网易适配器无需修改。第二项是由独立进程解析资源，向 C# 返回结构化候选。两项都已在应用启动入口组装。

**桌面可用范围仍为现有站点。** 正式应用没有注册 YouTube、Vimeo 或通用兜底站点。安装工具不会自动增加站点。阶段 0 的浏览器登录和分轨合成是独立实验。阶段 A 的联网测试只读取公开短片元数据，没有调用登录或媒体下载。

| 操作 | 当前行为 | 最终目标 |
| --- | --- | --- |
| 粘贴 B 站链接、短链或 BV 号 | 原自研适配器处理 | 不受外部工具安装、升级、故障影响 |
| 专属站点解析失败或需要登录 | 原入口保留上下文并处理 | 永远不通过兜底切换账号或改变范围 |
| 粘贴 YouTube 或 Vimeo 链接 | 桌面尚未接入 | 专属适配器负责授权和资源树，按需调用解析组件 |
| 粘贴其他站点链接 | 不启动通用解析进程 | 专属识别和分享提取结束后，仅允许合格的未认领网页进入访客兜底 |
| 从列表选择第 1、2、5 项 | 复用既有选择器的能力 | 列表只查摘要，按需取详情，显示实际文件名、保存目录及单项规格，用户确认后只提交所选项 |

## 2. 本版改动与 Core 边界

### A1　输入归属与恢复

公共流程只需要决定“这条输入由谁处理”和“这个请求是否已经绑定”。宽泛匹配如果排在普通适配器末尾，仍可能在分享提取前截走整行。为此引入可选的组装配置 `InputRouting`，已有 `new Sites(sites, accounts)` 调用继续可用。

| 文件 | 修改原因与限制 |
| --- | --- |
| [InputRoutes.cs](../../src/VideoDownload/Core/InputRoutes.cs) | 以注册 ID 分组，未标注的来源优先，其次为其他专属来源，最后至多一个兜底。候选由外部函数给出位置和文本，Core 不要求输入是 URL |
| [Contracts.cs](../../src/VideoDownload/Core/Contracts.cs) | `Sites` 复用同一套本地归属判断，按已保存的 ID 取原实现。`ISite`、`IAuthProvider`、`ResourceRef`、`Output` 均未增加成员 |
| [InputResolver.cs](../../src/VideoDownload/Core/InputResolver.cs) | 先确定归属，再调用一次对应站点。解析、授权及取消失败后不切换入口。分享局部编号绑定提取方 |
| [BookmarkLibrary.cs](../../src/VideoDownload/Core/BookmarkLibrary.cs) | 收藏按已绑定的入口 ID 与规范来源判重，入口必填 |
| [DownloadQueue.cs](../../src/VideoDownload/Core/DownloadQueue.cs) | 仅替换读取处理方的一处调用。缺失时给出可理解的失败原因，调度、暂存、恢复和发布不变 |
| [WebInputs.cs](../../src/VideoDownload/Infrastructure/Network/WebInputs.cs) | 识别网页候选并排除明显不适用的地址。域名与协议判断不进入 Core。仅本地筛选不能保证真实网络目标安全 |

同级直接匹配冲突时不猜测归属。分享文案中的局部编号如果无法对应到具体地址，保留原提取结果，对未确定的候选提示分行输入。不同来源能提取相同局部编号。新增专属站点只影响新的未绑定输入，已有队列根据文件处理方执行，历史和收藏按原入口重开。

**后续改动原则**　先尝试站点内部实现、依赖注入或组装配置。只有选择、提交、恢复等公共流程必须据此改变行为时，才提出最小公共契约变化。先写出公共决策和不依赖当前站点的反例，再做边界编译和运行回归。禁止在 Core 引入平台名、域名表、账号 Cookie、上游字段、脚本或协议分支。

### A2　独立解析组件

- [App.axaml.cs](../../src/VideoDownload/App.axaml.cs) 注册 `IMediaExtractor`、进程通信和工具配置。仅调用时检查依赖。普通站点运行不启动 Python 或 Node。
- [MediaExtractor.cs](../../src/VideoDownload/Infrastructure/Extraction/MediaExtractor.cs) 提供工具探测、单项候选与目录摘要三种操作。版本 1 消息仅经管道交换，校验请求与响应类型、字段、候选地址和分页进度。只返回必要信息，工具错误映射为本地错误码。
- [ProcessChannel.cs](../../src/VideoDownload/Infrastructure/Extraction/ProcessChannel.cs) 每次请求独立进程，最多并行 2 个，启动和执行预算 60 秒。请求上限 16 KiB，标准输出 2 MiB，错误流 128 KiB。错误流只限量读取，不记录原文。取消或超限终止本次进程树。
- [ExtractionTools.cs](../../src/VideoDownload/Infrastructure/Extraction/ExtractionTools.cs) 按版本定位两份 wheel，启动前校验 SHA-256。脚本和[依赖清单](../../src/VideoDownload/Infrastructure/Extraction/requirements.txt)内嵌在应用中。不使用系统的 yt-dlp 或全局 Python 包。
- [worker.py](../../src/VideoDownload/Infrastructure/Extraction/worker.py) 只接受指定提取器与 HTTPS 元数据范围，关闭自动下载、格式试下、用户插件、缓存和远程脚本。使用 `download=False, process=False`，不跟随任意嵌套结果。只提取候选，原文件、整片、DRM 和不适用轨道由后续站点策略在选择前排除。
- 本版没有通用浏览器会话参数、目的目录参数或任意开关。解析器不会替用户选画质或创建文件。候选中的短期 URL 只供站点内存使用，不得序列化进工作区。

**当前限制**　进程的 urllib 请求检查和 Node 命令限制适用于锁定依赖与专属站点实验，不构成未知站点的网络隔离。分页使用有界偏移读取摘要，重开后可能重复扫描前面的条目，尚未验证大列表的真实游标。运行时按本机 Python 3.13 和 Node 24 的常规 Windows 安装位置查找，跨平台部署及自动升级尚未交付。

## 3. 本机验收和复现

| 项目 | 结果 |
| --- | --- |
| Release 与依赖边界 | 0 个错误，0 个警告。Core 可单独编译，基础设施和桌面可脱离站点编译 |
| [入口路由](../../tests/InputRouting.cs) | 50 项断言，涵盖 R1–R4。含 B 站分 P 与短链、讲义站和通用文档服务倒序注册、无网址的图书编号、歧义与缺失处理方 |
| [解析组件](../../tests/Extraction.cs) | 21 项断言，覆盖模拟目录、单项字段、请求范围、组件缺失、摘要不符、乱码、超限、异常退出、超时与取消 |
| [固定响应夹具](../../tests/youtube/metadata_fixture.py) | 使用锁定库与虚构讲义提取器，记录到 1 次元数据请求，没有媒体请求、外部进程、旁路文件或 Cookie 头输出 |
| 真实工具与公开样本 | yt-dlp 2026.12.12、EJS 0.9.0、Python 3.13.5、Node 24.8.0。公开测试片返回 16 个候选，含独立 H.264 和 AAC。数量随上游变化，只断言样本身份和目标轨道 |
| 移除两份解析包后 | Protocols 185、Regression 107、Desktop 104、PhaseC 17、NetEase 25 项通过。阶段 0 离线分轨合成及 FFprobe 校验通过。随后恢复本版解析包并复验 |
| 安装与卸载 | [管理脚本](../../tools/Extraction.ps1) 的 Verify、Remove 和 Install 均已运行。只管理指定版本的两份 wheel，不改动浏览器配置和系统安装 |

在仓库根目录执行。常规回归使用 .NET 10，解析进程异常样本另需 PATH 中的 Python，媒体用例需要 FFmpeg 和 FFprobe。联网测试只在需要检查公开样本时运行。

```powershell
dotnet build -c Release -p:CheckBoundaries=true
dotnet run --file tests/InputRouting.cs
dotnet run --file tests/Extraction.cs
dotnet run --file tests/Protocols.cs
dotnet run --file tests/Regression.cs
dotnet run --file tests/Desktop.cs
dotnet run --file tests/PhaseC.cs
dotnet run --file tests/NetEase.cs
dotnet run --file tests/YouTubePhase0.cs -- offline

# 以下使用 PowerShell 7、Python 3.13 和 Node 24
./tools/Extraction.ps1 Install
./tools/Extraction.ps1 Verify
dotnet run --file tests/Extraction.cs -- --probe
python -I -B -S tests/youtube/metadata_fixture.py
dotnet run --file tests/Extraction.cs -- --public
```

工具目录为 `%LOCALAPPDATA%\Shiliu\tools\extraction\2026.12.12-ejs0.9.0`。执行 `./tools/Extraction.ps1 Remove` 只删除本版本通过校验的两个包。旧版本目录保留。当前恢复旧版需要一起恢复兼容的应用、脚本和锁文件，尚无自动切换。两份 wheel 保留各自许可证。随应用分发前还要复核 EJS 的 MIT、ISC 声明及所选运行时的再分发要求。

## 4. 下一步和完整开发顺序

**优先 B1 与 C1。** 浏览器身份和媒体传输可以分别验证。两条路径都沿用现有工程组织。D1 只依赖 A 与 C1，先交付能在桌面选择目录并下载的公开单条视频。D2 再接入登录。无需等待全部平台和协议就绪。

| 阶段 | 未来要做的工作 | 完成条件与失败时的处理 |
| --- | --- | --- |
| B1 外部登录交互 | 核对现有登录协调器能否承载真实浏览器。站点负责发起、等待、复验和取消。若公共展示确需扩充，用校园账号证明通用性 | 并发请求合并、超时和取消可退出、迟到结果无效。取消仍保留原勾选和路径 |
| B2 会话安全与恢复 | 设计专用配置授权、最小会话范围、退出清理、换号、身份失效和受限项重试。分别验证浏览器、应用、Windows 重启及长期有效性 | 访客、已登录无权与网络失败可区分。仅解除对应授权方的等待。无法确认账号时重新核对，不混用旧目录 |
| C1 独立 HTTPS 轨 | 从实验接入正式站点传输，使用共享并发及限速，验证 206、长度、版本、过期刷新、断点与本地无转码封装 | 长文件中断后仅复用已验证的范围。源改变需要确认重下。失败不发布，重试可复用合格输入 |
| D1 YouTube 单条 | 在站点目录处理观看页、短链和 Shorts，按稳定 ID 重建，提供可验证的画质和封装，复用选择器、保存预览、队列和历史 | 用户指定目录的成品通过 FFprobe，重复任务和同名冲突符合既有规则。无可用流时明确失败 |
| D2 YouTube 登录 | B2 完成后接入专属账号，验证本人获准保存且需登录的样本、重新授权和换号 | 对照访客失败与授权成功。账号无权不循环弹登录，解析失败不改道 |
| D3 列表与恢复 | 按页读取摘要，区分当前视频和完整列表，按需补全已选项，支持原序号、分目录和单项覆盖 | 百项选 1、2、5 只提交三项。身份变化后从首页重建，缺失目标必须确认 |
| C2 明文 HLS 点播 | 解析主从清单、音频组、TS、fMP4、初始化段和字节范围，核对结束标记及时间线，生成本地清单 | 丢片、时间线变化、未结束或受保护内容不能错误发布。对照第二个来源再提取共享能力 |
| C3 静态 DASH | 实现单周期清单、表示选择、初始化段、分片序列、时间轴、过期地址和独立音轨 | 仅复用版本一致的完整分片。未支持的结构不回退整片 |
| E Vimeo | 验证官方授权、普通页、播放器页、非公开入口和团队权限。将访问材料与稳定引用分开，只采用已支持的授权点播流 | 每种声明支持的协议都需真实授权样本从选择到发布。只有 Original、Progressive、备份或 DRM 时拒绝 |
| F1 通用入口安全 | 约束解析器全部出站连接、DNS、重定向、嵌入与清单子链接，隔离凭据和本地资源，限制深度和总量 | 真实危险连接未发出，其他任务可继续。未通过就保持通用入口关闭 |
| F2 公开来源映射 | 静态挂载一个访客兜底，先单项再列表。按来源隔离稳定键、计数、选项、偏好和断点 | 两个不同站点真实验收，另有不支持的反例。同编号内容不串用设置，默认不借用站点账号 |
| F3–F4 升级及发布 | 同域新增专属实现后演练旧任务恢复。候选工具独立安装、协议握手、样本回归、原子切换与回滚 | 新输入走专属，旧任务仍可恢复。升级失败保持上一版，在途进程使用原目录。停用兜底不破坏已保存的引用 |

## 5. 每阶段结束时要留下什么

1. 更新[分阶段清单](plan.md)，分别标记可解析、可提交和真实成品已验证。记录运行环境、命令、样本范围、失败原因、待验项及回退办法，隐去账号和签名参数。
2. 对照[工程约定](../../AGENTS.md)和[公共契约](../protocol-evolution.md)。涉及 Core 时列出用户或公共流程必须新增的决策，对照至少一个独立来源验证，执行边界构建及协议、站点、桌面回归。
3. 界面变更按[设计基准](../../design/README.md)复核双主题与窗口尺寸。用户只选内容、规格和目录。站点和工具的内部选择不增加下载引擎开关。
4. 真实账号、受限样本与公开访客结果分开记录。当前计划不包含动态应用插件、实时录制、受保护媒体解密、任意命令透传或委托 yt-dlp 下载。
