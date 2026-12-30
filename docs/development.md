# 工程开发模式

## 已确定的约定

全应用使用一个 [VideoDownload.csproj](../src/VideoDownload/VideoDownload.csproj)。模块用目录和命名空间区分。公共模型与调度在 [Core](../src/VideoDownload/Core/)，网络预算、暂存和媒体工具在 [Infrastructure](../src/VideoDownload/Infrastructure/)，具体平台在 [Providers](../src/VideoDownload/Providers/)，窗口与页面交互在 [UI](../src/VideoDownload/UI/)。

### 本地视频优化

[视频优化的边界与验证](video-optimization.md)独立于下载站点。Optimization 只依赖框架和所需能力，单独编译。应用入口注入队列、处理器、快照和运行工具，基础设施通过 IOutputStorage 和 IClipStorage 交换占用路径，界面只展示核对结果。旧的下载协议、断点和身份不承载本地优化任务。

Video2X 是用户按需安装的本地组件。发布脚本仅附使用说明，界面通过浏览器打开下载地址。版本、原包摘要、解压和工具验证由 Infrastructure/Video2X 管理。优化队列依据 IClipProcessor.Installed 决定等待项能否开始处理，组件缺失时仍可认领已有成品，其他项保留输出占用并等待手动重试。

### 对象创建与依赖方向

1. [Program.cs](../src/VideoDownload/Program.cs) 启动 Avalonia。[App.axaml.cs](../src/VideoDownload/App.axaml.cs) 是依赖组装入口，使用 Microsoft.Extensions.DependencyInjection 静态注册实现，创建主窗口，退出时释放容器。
2. 调用方定义自己需要的能力，通过构造函数接收依赖。站点实现依赖这些约定，公共业务逻辑无需引用具体站点。容器只在组装入口使用，不向业务类或视图模型传递 `IServiceProvider`。
3. 普通数据对象可以直接创建。只在需要替换实现或隔离模块时定义接口。站点会话、工作区和调度器随应用存活，选择会话、一次登录和单文件传输只保留到对应操作结束。

### 沿一次下载阅读代码

入口解析后核对原入口归属。[NodeIds](../src/VideoDownload/Core/NodeIds.cs) 在解析和创建选择会话时检查全树位置唯一，换号时先释放所有失效动态页占用的位置，发布前只检查新增子树。静态节点与当前身份已发布的位置保持唯一。队列快照只保存本地失败分类、数值进度和恢复能力，异常原文和进度阶段说明仅供本次界面使用。具体规则见[公共契约](protocol-evolution.md)。[队列与工作区职责调整记录](queue-workspace-refactoring.md)列出了现有分工、迁移步骤和回归入口。

1. [公共契约](../src/VideoDownload/Core/Contracts.cs)中的 `Sites` 汇集所有 `ISite` 和可选的 `IAuthProvider`。[InputResolver](../src/VideoDownload/Core/InputResolver.cs) 由启动入口注入，保留提取方和历史规格。URL、资源库新增、历史重开和单条重试都经该入口。首次解析和单条重试共用同一请求，最新结果决定是否登录和登录到哪里。站点将入口位置、默认勾选、快捷范围和目录规则放进 `Catalog`。
2. [选择器](../src/VideoDownload/UI/Picker.cs)对 URL 和资源库使用同一入口。[Selection](../src/VideoDownload/Core/Selection.cs) 按树上的继承与例外计算勾选，按文件生成保存预览。附件和正文可分别重试。
3. [提交](../src/VideoDownload/UI/Submission.cs)先补全所选分支，再交给 [Preflight](../src/VideoDownload/Core/Preflight.cs) 核对可用性、重名、重复任务与可用空间。[账号交互](../src/VideoDownload/UI/Accounts.cs)保留选择会话，登录完成后更新可用选项。
4. [DownloadQueue](../src/VideoDownload/Core/DownloadQueue.cs) 负责调度、取消和最终发布。[Workspace](../src/VideoDownload/Core/Workspace.cs) 保存稳定引用、输出意图及任务状态。重启后中断项等待手动继续。
5. 站点只向暂存位置写入，调用 [MediaTools](../src/VideoDownload/Infrastructure/Media/MediaTools.cs) 处理本地媒体。站点策略决定可复用哪些输入，公共队列收到成功结果后才发布文件并归档。

[DownloadQueue](../src/VideoDownload/Core/DownloadQueue.cs) 发布前保存已校验成品的长度与 SHA-256。若进程在移动文件后、保存队列状态前退出，继续任务时可以认领与发布记录完全匹配的成品。普通目标重名走冲突处理。队列状态保存成功后清理该文件的暂存目录。

[文件明细](../src/VideoDownload/UI/JobDetails.cs) 从任务保存的成品路径构建目录树，相同目录合并展示。队列状态变更时更新可见行，下载中的字节进度复用窗口定时器刷新。明细不解析站点数据，也不扫描暂存目录。每个媒体文件开始时由 MediaTools 确定工具目录，合并和校验使用同一次解析的结果。

下载队列的[速度曲线](../src/VideoDownload/UI/DownloadGraph.cs)只在窗口内保留最近 30 秒的总速率样本。沿用 400 毫秒刷新周期，与数字共用正在占用下载连接的文件速率。停止传输后保留并淡化末次曲线，最小化或离开队列时不采样，不补画缺失时段。筛选、主题切换和改变窗口大小不重置样本。工具页保留原有波形。

[界面动效](../src/VideoDownload/UI/Motion.cs)只作用于控件。跨页导航、打开队列文件明细时播放一次，状态刷新和重建列表不重复播放。设置中的「高级设置 → 减少界面动效（本次运行）」关闭装饰性过渡，继续更新数据和焦点提示。单文件任务可直接显示分片阶段，批量任务保留汇总和完整目录树。运行 `dotnet run --file tests/Desktop.cs -c Release` 验证。设置 `SHILIU_SCREENS` 为已有的测试目录后，额外采集一个完整的速度时间窗并导出[深浅色基准](../design/gallery.html#parallel)。

### 提交、调度与快照

[历史记录](../design/README.md#历史记录批量操作)按已归档任务选择。[历史页](../src/VideoDownload/UI/History.cs) 保存当前搜索范围内明确勾选的任务 ID，复制只取已完成的成品路径。单条和批量移除都经 `DownloadQueue.RemoveHistory` 核对已确认 ID 并整批保存。历史移除不调用取消下载或暂存清理。外部文件保留，后续预检按剩余记录判重。重启、保存失败和独立文档来源用 QueueWorkspace 验证，交互及深浅色用 Desktop 验证。

首次发布前只维护当前数据格式。工作区不迁移开发期数据。任务和收藏必须带入口 Site，媒体规格直接保存 QualityLimit，无法解析的工作区由存储层备份。当前快照的任务恢复、偏好、收藏和发布认领继续按重启场景验证。见[边界复查和修复记录](core-boundary-reassessment.md)。

- 窗口负责确认，调用 [QueueCommands](../src/VideoDownload/Core/QueueCommands.cs) 的 CommitSelection 提交同一选择会话及已确认清单。队列复核会话版本、计划、目标占用和已有记录。预检时跳过的文件也要逐项核对，命中变化则返回重新预检。先保存再锁定位置。失败时通知前撤销任务和偏好。单文件重试用 RetryFile，按任务与文件 ID 校验。重下只允许用户已确认的文件 ID。
- 批量暂停来源记录到各个文件。取消尚未完成时暂时禁用批量操作，状态变化时更新按钮。全部继续只恢复批量暂停的文件，已单独启动的文件不阻止其他文件转入等待。保存失败还原恢复前的状态和暂停来源，队列和文件明细都显示存储错误，恢复后清除。
- [桌面工作区和预检接口](../src/VideoDownload/Core/OutputContext.cs) 只提供所需能力。应用设置使用 SavePreferences，收藏由 [BookmarkLibrary](../src/VideoDownload/Core/BookmarkLibrary.cs) 保存。普通保存不触发队列调度。存储恢复或调度上限改变时由窗口重新安排 Pump。
- [工作区](../src/VideoDownload/Core/Workspace.cs) 负责启动恢复及保存故障状态。[WorkspaceFile](../src/VideoDownload/Infrastructure/Storage/WorkspaceFile.cs) 读写同一份 JSON，通过同级临时文件原子替换。任务和待清理记录一起保存。[OutputStorage](../src/VideoDownload/Infrastructure/Storage/OutputStorage.cs) 检查实际文件与磁盘，队列占用和另存规则留在公共层。
- 修改上述流程后运行 `dotnet run --file tests/QueueWorkspace.cs -c Release`，并按公共契约运行协议、队列及桌面回归。专项检查覆盖保存失败回滚、重试隔离、错误恢复、当前快照往返和窗口写入口。

### 共享预算、清理与选择性能

[Bandwidth](../src/VideoDownload/Infrastructure/Network/Bandwidth.cs) 由应用单例提供。窗口初始化和设置修改时应用并发与总限速。网络策略通过构造函数接收同一个 `ITransferBudget`，按响应流申请主机配额、按实际字节计费。站点可降低自身并发。队列按 [JobRotation](../src/VideoDownload/Core/JobRotation.cs) 轮转，任务数与每个任务的文件数分别限制。仅同一处理方明确允许时，才在一个任务中并行处理多个文件。每个文件独占运行令牌、断点和发布记录，暂停与关窗会取消对应的全部运行实例。播放协议、分块大小、源的版本校验和重试策略留在站点内部。媒体工具在每个外部进程执行期间持有独立处理槽。

共享 HTTP 预算按用途分别排队，避免长时间下载占满解析所需的全局或同主机名额。两类响应按需申请，互不借用，共用字节限速。重定向先释放旧响应，再按原用途向目标主机申请。

| 用途 | 全局上限 | 同主机上限 | 适用请求 |
| --- | --- | --- | --- |
| 下载（默认） | 默认 16，高级设置 1–32 | 默认 8，高级设置 1–16，同时受全局上限约束 | 完整文件、附件、媒体分块和分片 |
| 解析（`TransferPurpose.Metadata`） | 2 | 1 | BIMSA 和 PIRSA 页面及文件头预检、网易课程接口、网易和 B 站播放列表、订阅目录与版本查询 |

例如同时下载四份同主机课件时，仍能核对该主机的另一份课件，并在另一主机读取讲次页。两项解析都占用时，后续解析只等待解析名额。共享预算仅统计经 `ITransferBudget` 申请的响应。运行 [协议回归](../tests/Protocols.cs) 验证两类配额、取消和补位。

完成、跳过或移除未完成文件后，队列把待清理记录与状态一起保存。记录由输出 ID 和目标文件路径组成，私有目录统一由 [TemporaryDirectory](../src/VideoDownload/Infrastructure/Storage/TemporaryDirectory.cs) 推导。队列通过 [ITemporaryStorage](../src/VideoDownload/Core/ITemporaryStorage.cs) 定位暂存并等待清理退出。快照保存成功且登记清理占用后即可通知调度补位。设置和队列共用 [TemporaryCleanup](../src/VideoDownload/Core/TemporaryCleanup.cs)，清理时复查活跃引用、目录边界和链接。清理失败时保留登记，用户可在设置中核对和重试。

选择会话按批次补全已定位的普通分支。用户改变勾选、类型或登录身份后应重新计算待加载范围。身份恢复和缺失路径按页复查。独立目录样本见 [通用回归](../tests/Protocols.cs)，选中范围与缓存的性能数据见 [阶段 C 验收记录](bilibili/phase-c-verification.md)。

### 站点按能力组合

普通站点直接实现 `ISite.Download`。需要多种方式时，站点在自己的注册入口选择策略组合，再依据具体文件、实际响应和已有断点决定执行方式。策略参数随站点实例存活，断点格式由站点维护，成品意图只保存会影响输出的选项。可参考 [B 站策略配置](bilibili/phase-c-development.md#阶段-c1-站点策略配置)。新增优化只涉及取流或缓存时，修改范围限定在站点目录。涉及多个实现复用的独立能力时，再评估提取到基础设施层。

同一站点的适配器、下载策略、API 客户端和站点内部数据结构一起开发、一起交付。例如 B 站实现可放在 `Providers/Bilibili/` 下。各能力可以独立替换或复用，一个站点可以提供多种策略。无需登录的站点可以省略登录适配器。

| 站点能力 | 需要回答的问题 |
| --- | --- |
| 地址识别 | 能否处理这个地址，入口定位到哪里？ |
| 资源列表解析 | 该入口有哪些可选内容、层级和附件？ |
| 下载配置 | 当前资源和账号支持哪些画质、字幕和其他选项？ |
| 下载策略 | 站点如何按用户选择取得并生成目标文件？ |
| 登录适配 | 站点支持哪些登录方式，如何处理登录会话、验证身份和退出？ |

新增或修改公共契约前，先说明选择、提交或恢复流程需要据此做什么决定，至少用一个脱离当前站点实现的样例验证。只改变取流、协议解析或断点格式的需求留在适配器。共享媒体工具接收策略的校验要求，新增站点的输出格式无需修改队列或选择器。

评审公共契约时逐项回答以下问题。

1. 选择、提交或恢复需要做出什么新决定？如果只改变取流、轨道顺序或校验方式，由策略处理。
2. 换成文档、课程或播客，能否用同一套流程？用非本站样例固定行为，包括同一内容的不同树形表示。
3. 选项的值在哪个范围内有效，能否批量设置，如何进入偏好、历史、任务判重和重启恢复？
4. 现有能力是否已经能表达需求？协议参数、游标和断点保存在站点内部。

文件级标识默认只随这份文件使用。登录依赖、分页状态、加载失败也应能在混合来源目录中独立处理。用 [Protocols.cs](../tests/Protocols.cs) 的非站点样本固定这些行为。

执行 `dotnet build -c Release -p:CheckBoundaries=true` 可验证依赖方向。Core 和 Manifests 分别仅引用 .NET 基础库。加入 Infrastructure 时额外引用 LibGit2Sharp。最后加入窗口和 UI，检查均排除 Providers 和组装入口。该检查捕获编译依赖。对于依赖某个站点的标识、文案或目录形态的隐含规则，仍需用不同来源的回归样本检查。

采用编译期已知的站点实现，在启动时显式注册。允许增加一个静态注册的通用媒体入口，暂不实现动态插件或将下载委托给外部解析工具。用户只选择内容、输出和保存位置。

### 自研优先与通用解析兜底

[阶段 A 已交付](media-extraction/phase-a-and-roadmap.md)通用本地路由和独立解析组件。桌面尚未注册通用入口。具体边界见[多站点解析设计](media-extraction/design.md)，实施顺序与验收用例见[分阶段开发计划](media-extraction/plan.md)。

**Core 保持通用。** 先用既有契约及组装配置表达新能力。只有公共流程必须据此作出新决定时才变更契约。`InputRouting` 在启动处接收候选切分函数与注册 ID，未声明角色的实现默认自研。具体网址、域名、提取器、进程和播放协议规则留在 Core 之外。除站点样例外，使用与网页无关的图书编号验证协议独立性。

1. **输入路由。** 新输入先匹配自研及其他专属适配器，保留分享文案提取方与局部编号。仅对无人认领且通过安全检查的完整网页 URL 尝试兜底。将兜底与专属识别分开，不能依赖注册顺序或宽泛的 `Matches`。URL 与资源库新增共用本地归属判断，收藏判重直接比较入口与规范来源。
2. **失败与恢复。** 命中后不因登录、超时、无权、无合适流或取消切换入口。已绑定的请求、历史和收藏按原入口处理，队列按原文件处理方执行。新增专属适配器只改变新输入的匹配。原处理方缺失时保留恢复信息，不自动迁移断点。
3. **解析与账号。** 专属站点可内部使用 yt-dlp，通用入口最后才调用它。工具只解析资源与播放信息，不负责下载及后处理。通用入口默认访客，账号由专属授权方按站点隔离。来源标识、文件键和选项作用域必须能区分不同来源的同编号内容。禁止将临时地址、凭据或解析原文写入工作区及日志。
4. **选择与执行。** 站点把结果映射到既有资源树和媒体能力。用户勾选、目录与编号规则、路径预览、预检和判重沿用公共流程。执行时重新取址，C# 策略经共享预算下载媒体流，指定本地轨道映射，由 MediaTools 封装并校验，队列负责发布。新增解析路径不回退到原始文件、备用完整 MP4 或渐进式整片。已有自研站点的文件能力不变。
5. **接入验证。** 同时用独立文档来源证明专属优先、分享提取、兜底只调用一次、失败不改道和旧任务归属不变。按解析、可提交、真实成品分别记录覆盖情况。工具独立锁定版本、核验和回退，不影响无依赖站点。

**BIMSA 单文件。** [BimsaSite](../src/VideoDownload/Providers/Bimsa/BimsaSite.cs) 将官网播放器明确声明的公开合轨 MP4 作为本站唯一播放源直接保存。播放页与视频接口输入统一到规范播放页，预检和执行分别复查讲次。此特例不适用于其他站点和通用提取器，不猜测原文件或备用地址。公开 PDF、PPTX 使用独立课件链接，去掉随机查询参数，保留原后缀。两类资源均为访客固定文件，按类别区分稳定引用，中断后确认重下。详见[取址与验收](bimsa/download-investigation.md)。

**PIRSA 单文件。** [PirsaSite](../src/VideoDownload/Providers/Pirsa/PirsaSite.cs) 识别八位讲次页与独立 PDF 直链，保留前导零。视频和课件各自默认选中一个文件，分别使用 `v1:video:编号` 和 `v1:pdf:编号`。视频解析、预检和执行都核对规范页及官网播放器声明的唯一同编号公开 MP4。仅为 PIRSA 的这一固定播放源开放直接保存，缺失、歧义或地址变化立即失败，不猜地址、不转交。PDF 预检与下载独立访问课件主机。本地 PIRSA 课程目录 `课程分类/PIRSA.json` 使用本地清单 v1，合集页作为参考网页，讲次页和 PDF 各自作为资源入口。打开目录只读本地数据。清单整体限制为 8 MiB、25000 个节点和 16 层。

PIRSA 和 BIMSA 各自允许同一任务内的多个文件并行下载。清单入口按实际文件处理方判断，混合处理方仍遵循队列限制。默认连接配置下，将「每个任务并发文件数」设为 4 即可同时传输四份同主机课件。固定文件各自只用一个完整响应。「单文件并发分块数」仅影响支持分块的来源。YouTube 音视频共享每文件上限，B 站分块和 HLS 并发还受站点策略约束。调低连接上限不打断已经获得配额的请求，后续请求按新上限补位。

PIRSA 和 BIMSA 复用 [FixedFileHttp](../src/VideoDownload/Infrastructure/Network/FixedFileHttp.cs) 和 [PDF 尾标记校验](../src/VideoDownload/Providers/FixedFileValidation.cs)。各自限定可请求的地址与文件头，传输层禁用重定向和 Cookie，按实际主机申请共享预算。预检仅读取文件头，下载使用完整响应，中断后确认重下。视频交由 MediaTools 校验本地容器及音视频轨道。运行 [离线用例](../tests/Pirsa.cs) 或 `dotnet run --file tests/PirsaPublic.cs -c Release -- --download` 复查两个公开样例，后者需可用的媒体工具，省略 `-- --download` 只预检。

### 资源树与流程边界

BIMSA 活动页复用现有目录、快捷范围、固定格式和预览能力。按活动标题建目录，综合 Markdown 放在根目录，视频和课件按组建子目录。单文件沿用原键，综合资料以活动目录、编号与 Markdown 内容摘要复查版本。只有排期的条目用无文件、无加载器的叶节点及原因展示，不能勾选，不生成任务。公开链接失效由逐项预检隔离。站点 HTML、讲次权限、日程与 Markdown 渲染仅在 [Providers/Bimsa](../src/VideoDownload/Providers/Bimsa/) 中处理。

BIMSA 单讲播放页提供活动目录时，反查活动包含当前视频后附加同版综合资料。清单入口通过 IManifestFileSource 离线识别录像与课件，[BimsaOverview](../src/VideoDownload/Providers/Bimsa/BimsaOverview.cs) 保留清单里的完整译述和原址。ManifestDownloads 按注册顺序选用匹配章节的 IManifestOverview。IncludeForDescendants 决定从下级目录或单文件进入时，是否在最近的适用祖先目录附上说明。批量入口每门一份，说明可单选，按清单、版本和章节判重，预检和执行均复核原文件。运行 [BIMSA 回归](../tests/Bimsa.cs) 和[独立图书样例](../tests/RecommendedDirectory.cs) 核对目录、预览与发布。

URL 与资源库共用[任意深度的资源树](resource-tree.md)。节点可有自身文件、子节点或两者兼有。快捷范围、内容计数单位和目录选项由适配器或资源库描述。初始范围和快捷范围应预先定位目标本身，缺失时保留显式提示，等待手动定位、重选或确认部分提交。公共层根据节点关系和能力执行操作，不根据站点、显示文字或固定层数推断语义。

资源库交换格式、选择树、磁盘目录和任务清单分别演进。提交时按最终文件保存稳定引用、输出规格和路径。站点策略解释引用、刷新临时地址并决定能否续传。

来源可通过 `Node.InlineWithParent` 标记允许合并显示的中间分组。父节点已加载完成、仅有这一个子节点且两者都无自身文件时，选择器在父行直接展示该分组的内容。原始树、选择继承和目录规则保持不变。

### 文件能力与选择

按[通用下载契约](protocol-evolution.md)声明类型标识、可选分页和输出规格。每个文件显式声明类型标识，固定格式文件提供扩展名即可省略输出选项。不同类型可按组设置，单个文件可以覆盖。来源声明可选格式和成品后缀，选择器统一生成预览。预检返回的后缀改变时，返回选择页重新确认。公共层不推断编码与后缀的对应关系。

节点可用 `LoadOnlyOnDemand` 明确标记只能由用户展开或直接选中的延迟子目录。该标记用于逐步探索的分支，避免继承勾选和「展开全部」请求整张图。已加载的内容仍参与普通选择和提交。[NodePages](../src/VideoDownload/Core/NodePages.cs) 管理游标、并发请求和身份失效。恢复路径、延迟关闭类型和寻找原单选文件由选择会话处理。选择会话内统一调用 `Selection.Expand`，手动展开使用 `Selection.CanExpand`，补全、清单、提交按钮和预检统一使用 `Selection.NeedsResolution` 的判定。同一身份可用 `RefreshOnIdentityChange` 配合 `LoaderSite`，独立或多个授权方用 `IdentitySites` 声明。分页中发现的授权方也属于该目录的身份依赖。从第一页重新加载时，适配器必须重建该轮分页专用的游标和去重集合。当前目录和批量待选目录一同失效，旧行只保留给选择恢复。独立分支可继续补全，用户确认后才部分提交。

文件格式使用 `Options.Format`。媒体能力集中在 [MediaProfile](../src/VideoDownload/Core/MediaProfile.cs)，分别由 `OutputProfile.Media` 声明静态能力、`Availability.Media` 返回当前候选、`Options.Media` 保存有效选择。站点在预检时确认可校验的目标格式并估算暂存空间，执行时用 `MediaExpectation` 声明容器与编码。`Resource.Media` 由媒体配置推导。调用 `Mux` 时站点通过 `MediaMapping` 指定输入和轨道，工具核对后缀、实际容器、轨道和编码。预检只汇总可提交文件的成品和额外暂存字节，直接保存的文件无需预留双份。

换号时分别恢复同一节点的自身文件和目录范围。父目录未选时，明确勾选的未展开目录仍是恢复目标。整枝匹配完整的节点标识路径，继承勾选的按需目录仅重放影响选择的已探索页。新页发布后按实际选中的后代文件核对该范围，空分组不算找回。正文与附件如何分布不影响 `Selection.OptionalSample` 的预取判断。单文件按 `Node.Id`、`Site`、`Key` 核对，替换和缺失均需用户确认。单文件覆盖及提交记录采用相同的标识范围。历史没有节点路径，仍按稳定资源引用匹配。

分页首页同样由 `Node.Expand` 发布。解析标题时若已取到首页，可在首次加载时消费一次缓存，之后从首页重新请求。直接加入 Children 的静态节点会跨刷新保留。续页只能读取上一页交接的快照，重试或取消不能污染原游标的去重集合。自动恢复逐级核对路径前缀。

每种 `MediaModeProfile` 独立声明容器、原生音频或固定后缀，以及是否支持章节。选择器和有效规格使用同一判断。`MediaQualityChoice` 提供配置组内的数值上限与文案，不从全局偏好复制画质值。只保存有效规格，详见[选项适用范围](protocol-evolution.md#22-分开可选能力用户选择确认成品)。

### 登录与权限

网易云课堂与网易公开课使用[官方网站登录](study163-open163/verification.md)。每站的授权服务和下载适配器共用一个账号实例。网页步骤由桌面层托管，站点独立复验身份。两站的目录、取址、传输与点播清单均在 Providers 内实现。公开课的可见范围也可能随账号改变，登录后要从首页重建目录。

遵循[通用登录能力与站点策略](authentication.md)。按当前操作、文件和规格判断访问条件。建议登录可跳过，只有必须登录的部分进入待登录流程。公共协调器按注册信息调用站点策略，视图按交互类型展示，成功后复查权限并恢复触发位置。

选择会话在手动展开、自动补全和嵌套恢复时都传入目录入口站点。目录优先使用挑战指定的授权方，其次为加载器声明的 LoaderSite，缺省跟随入口。自身文件的处理方不影响目录授权与刷新。外层保留该目标供预检和登录后重试。

登录、重新登录和退出统一进入 [IdentityChanged](../src/VideoDownload/UI/Accounts.cs)。先失效该身份相关的待选目录并清理样本，当前选择页已关闭也要执行。仅当前会话立即复查选中分支和临时预览目标。队列的待登录项由实际授权站点解除。

授权服务可单独实现 `IAuthProvider`，提供自己的名称和身份标识。设置列出下载站点与授权方的并集。资源库每次添加一个入口，登录返回后复用原解析请求。

### 选择会话与任务快照

`Selection` 保留选择会话入口，协调以下内部对象。每次会话重新创建这些状态，站点和 UI 无需持有它们。新增规则先确定归属，避免在视图、预检和恢复中分别推断同一件事。

| 对象 | 职责 |
| --- | --- |
| [SelectionState](../src/VideoDownload/Core/SelectionState.cs) | 维护范围、类型开关、自身文件例外和已提交位置。只计算勾选，不请求目录 |
| [SelectionRecovery](../src/VideoDownload/Core/SelectionRecovery.cs) | 判断哪些目录应补全，按完整路径定位和重放身份变化前的选择。游标与请求由 NodePages 管理 |
| [OutputIntent](../src/VideoDownload/Core/OutputIntent.cs) | 比较明确规格、配置组和后缀。历史与单文件覆盖共用判断 |
| [OutputPlanner](../src/VideoDownload/Core/OutputPlanner.cs) | 管理偏好、覆盖、历史和已确认后缀。预览与预检共用路径生成规则 |

`Resource` 保留类型、计数、候选和预览能力。`Output.File` 只保留 `ResourceRef(Site, Key)`。预检从当前节点读取能力，队列和历史使用稳定引用、路径和有效规格。格式、容器标识与正画质上限为组内选项，共用 `Output.OptionScope`。全局偏好不传播组内值。历史与单文件覆盖遇到跨组或作用域缺失时，即使标识相同也要确认。普通固定文件、指定格式和指定容器还要按成品后缀比较，忽略文件名、目录和后缀大小写。固定媒体仅有原后缀变化时沿用现状，后续评审按[已接受的例外](protocol-evolution.md#固定媒体后缀例外)忽略。登录或重开后，单文件意图与当前规格存在差异时，预检隔离该文件并展示差异。接受变化只更新选择会话，下一次提交重新核对。

## 模块边界与后续讨论

预检默认逐项执行。YouTube 本地清单中的单视频链接和播放列表中的视频按稳定 ID 列出。入队前确认目录、路径、历史、重复和选项，大小暂记未知。直接粘贴单条地址仍先读取标题和样本。用户主动核对时串行查询。登录和专属环境见[轮换和复验](youtube/login.md#轮换和复验)。

YouTube 所有任务共享 1–4 个文件位置，默认 2 个，仍受任务数及每任务文件数约束。空位启动后才取播放地址，本站同时只解析一条，拿到可验证的独立轨道后检查成品和暂存空间并开始下载。临时网络错误最多延迟 2 秒、4 秒重试两次。限流或人机验证暂停本站等待项，请在确认后手动继续。单项无权或无合适流独立处理。

本地清单中带稳定 YouTube 播放列表地址的章节由 [YouTubeOverview](../src/VideoDownload/Providers/YouTube/YouTubeOverview.cs) 生成一份可单选的综合.md。单讲入口附上完整课程目录和清单已有的简介、讲师、日期、时长与公开链接。仅依据确认的清单版本生成。运行 `dotnet run --file tests/YouTube.cs -c Release` 验证离线清单、单讲、暂停、补位与发布。

[YouTube 阶段 0](youtube/phase-0.md) 仍是独立实验。桌面已通过 [YouTubeSite](../src/VideoDownload/Providers/YouTube/YouTubeSite.cs) 注册单条与专用账号，站点选择播放轨、核对版本、经共享带宽预算下载并调用本地媒体工具。使用原有 ISite、MediaProfile、Selection、Preflight 和 DownloadQueue，无任务迁移。专属身份经[一次性授权](youtube/login.md)传给解析进程。播放列表复用动态资源树，保留视频位置与文件引用的区别。详见[进度表](media-extraction/progress.md)和[站点矩阵](media-extraction/site-matrix.md)。

[YouTube 按需恢复试验](youtube/login.md#按需恢复试验)默认关闭，运行模式由启动入口注入。仅针对明确启用且经人工登录绑定的专用环境。启动复验不能拉起浏览器，业务请求可在两次明确未登录并隔离快照后合并一次恢复。验证不明、换号或人机验证需人工确认。队列、通用入口和其他站点不负责恢复。运行 `dotnet run --file tests/YouTubeRecovery.cs -c Release -- --offline` 和 `--browser` 核对模拟场景与临时 Edge 离线交接，不能据此推断真实账号能长期保留登录。

YouTube [定时刷新试验](youtube/login.md#定时刷新试验)仅在 `scheduled` 模式下为手动绑定的账号启用。手动采集后每 110 分钟刷新，重启后等第一次下载取址再刷新并重新计时。若旧快照已被明确否定并隔离，下载才可按绑定尝试恢复。授权下载解析遇到人机验证时最多刷新并重试一次，同一次取址最多打开一次专用 Edge。官网要求人工操作、身份不符或再次遇到验证即停止。普通复验不重新计时，退出与切换账号取消计时和交接。用 YouTubeRecovery 模拟跨重启、隔夜失效、定时交接和失败停止。队列、公共账号协议和其他站点不参与。

YouTube [登录与解析诊断](youtube/login.md#登录与解析诊断)留在站点内。按本次操作串联复验、轮换净变化、快照保存、恢复决策与访客或授权解析，禁止记录账号、凭据、地址及原始响应。用 `./tools/YouTubeDiagnostics.ps1 -IssuesOnly` 只读核对时间间隔。修改后运行 `dotnet run --file tests/YouTubeLogin.cs -c Release -- --offline` 和按需恢复离线回归。

YouTube 的音视频轨共用 1–4 个分块槽，默认 2 个。每轨首块 512 KiB，后续最多合并 4 个连续缺块，按实际偏移写入并串行登记各轨断点。逐块核验摘要，空洞不计为已完成。每个响应仍受全局限速、连接总数和同主机限制，强 ETag、长度或版本不一致时不得合成。

YouTube 分段遇到提前断流、网络超时、HTTP 408 或 5xx 时，释放响应后按原范围最多再试两次。仍失败时，每次文件执行最多为网络故障重新解析一次，之后按 512 KiB 单块补缺。网络故障与地址过期合计最多刷新两次。限流和验证按原规则暂停。重试、重启和刷新时，若原音视频组合仍在当前允许的候选中，优先使用它。复核两条轨道的版本和分块摘要后立即报告已验证字节，未完成的响应不计入断点。原组合已变化或断点损坏时仍需用户确认重下。

YouTube 每个分块最多手动跟随 3 次媒体跳转。每跳只接受同一资源、格式、长度和版本的 HTTPS `*.googlevideo.com/videoplayback`，不得在目标地址中指定范围。释放原响应和配额后，向目标主机重新申请配额并发送相同的 Range，只接收准确的 206 响应。音轨和视频轨各自在内存中复用校验通过的地址，刷新或重启后重新解析。断点格式不变。

YouTube 每页读取最多 99 条摘要，在续页另查上一页的末项。播放列表样本按需核对。YouTube 用首页返回的列表原名展示并建目录，列表名缺失时使用列表 ID。视频摘要必须有稳定 ID。缺少标题的条目不展示、不预检，仍计入原序号、重复次数和翻页边界。选择“整个列表”时由选择会话补全各页，有标题的视频在执行时判断能否下载。

### 本地清单与下载的边界

[推荐课程库](subscriptions/recommended.md)通过清单模块的 IPublicationSource 查询版本、判断更新方向和获取指定版本，IPublicationStore 保存目录缓存并分配安装路径。[地址解析器](../src/VideoDownload/Infrastructure/Network/SubscriptionSources.cs)实现 ISubscriptionResolver，按规范化地址构建公开 HTTPS 或 [Git 来源](../src/VideoDownload/Infrastructure/Network/GitCourses.cs)。[订阅服务](../src/VideoDownload/Manifests/Subscriptions.cs)按来源隔离，管理设置、后台检查和自动更新。HTTP 条件请求、摘要校验、Git 提交、文件对象和跳转均留在基础设施层。来源由 App 注入，网络读取使用共享预算。检查目录不读取课程站点，不使用本机 Git 或站点登录信息。

手贴链接沿用原解析器。推荐目录通过 IRecommendationDirectory.Open 提供单文件来源，InstalledEdition.Recommended 记录安装入口，重启后按原入口检查更新。推荐默认关闭启动检查。首次进入推荐页时，[Git 传输](../src/VideoDownload/Infrastructure/Network/GitUploadPack.cs)仅请求分支、提交和树，由 [GiteeRepository](../src/VideoDownload/Infrastructure/Network/GiteeRepository.cs) 使用内置 libgit2 缓存在专用裸仓库。用户明确下载时才按所选提交和路径读取一个文件对象。清单编号尚未知时，先取正文再匹配已有本地文件，已安装项始终核对原编号。升级 LibGit2Sharp 时同步核对固定原生库及 GitPackIndex 的接口，运行 [推荐目录回归](../tests/RecommendedDirectory.cs) 和真实仓库回归。

推荐课程库按入口只读，应用管理的推荐副本在各个页面都只读。IManifestFiles.IsManaged 区分应用分配的路径与用户选择的外部文件，路径规则留在存储层。外部文件在本地入口可编辑。首次关联需明确选择路径，之后推荐更新在该路径写入已校验的发布原文。有本地修改时手动确认覆盖，自动和批量更新跳过。手贴的普通订阅继续使用三方合并。应用不执行 Git 提交和推送。

本地编辑大纲默认折叠。按标题查找时以节点编号定位，仅临时展示匹配路径。章节的 B 站状态独立于大陆链接，不参与下载入口选择。保存本地 JSON 尽量保留字段次序、换行和未改动的原文。未知扩展仍只读。

已关联文件的编辑进度保存在原 ShelfEntry 的 Working 中。保存、更新和恢复前校验磁盘摘要，写入前登记 Pending，成功后保存上一份文档和对应发布基准。启动时按文件摘要完成或撤回中断的写入。合并用发布原文、本地文档、目标原文，不能取混合结果作为发布基准。运行 [Subscriptions](../tests/Subscriptions.cs)、[Publication](../tests/Publication.cs)、[Manifests](../tests/Manifests.cs) 和联网的 [RecommendedPublic](../tests/RecommendedPublic.cs) 核对中断恢复、编辑及发布流程。

资源库并列展示站点收藏、订阅、本地清单和草稿。清单不需要公共下载流程做新判断，因而不修改 Core、站点契约、Workspace 或队列快照。[Manifests](../src/VideoDownload/Manifests/) 在边界构建时只引用 .NET，独立检查协议、编辑会话、文件关联和冲突判断。[ManifestFiles](../src/VideoDownload/Infrastructure/Storage/ManifestFiles.cs) 实现清单模块声明的 IManifestFiles，由 App 注入。每个关联或草稿保存到独立私有文件。外部 JSON 不能指定客户端读写路径。

阅读和草稿预览默认收起分组，展开和搜索不联网。已关联清单提供「下载列表」和「下载」，草稿预览和排期没有下载操作。搜索只改变展示，下载列表仍定位整个分组的资源条目。返回清单保留展开状态、搜索和来源选择。

虚拟列表中的[课程说明](../src/VideoDownload/UI/CourseDescription.cs)在测量时根据当前可用宽度判断文字是否截断，并将「展开全文」计入本次行高。若等到布局完成后才显示按钮，长短行交替进出视口时，滚动位置的反复修正可能抵消滚轮位移。清单桌面回归用混合行高逐格滚动到末尾。

章节和参考网页可并列展示原版和大陆链接。仅在本地唯一识别出站点时提供「从链接下载」，通过原站点选择器处理分集、播放列表和授权。章节自身链接保留该章节及祖先目录，参考网页链接保留祖先目录。两类链接均与列表分开选择，不推断分 P 和子节点的对应关系，不替换子条目的地址。用 `dotnet run --file tests/Desktop.cs -c Release` 验证指定 P 和整条视频。

[ManifestDownloads](../src/VideoDownload/Infrastructure/ManifestDownloads.cs) 通过应用入口注册为内部目录，仅处理已绑定请求。列表按层级构造资源树和默认启用的目录规则，通过 InputResolver 确定处理方。IManifestFileSource 在地址唯一确定文件时提供离线引用，PIRSA 视频和 PDF 分别在预检和执行时核对。普通单文件来源可按需解析，复杂目录单独点击「下载」沿用原站点选择器。任务和历史保存本地关联编号、清单与目标摘要、来源选项和处理方摘要，文件按原站点稳定引用执行。清单变化后历史重开要求重新选择，已提交的文件独立于本地清单。

运行 `dotnet run --file tests/Manifests.cs -c Release` 复验离线协议、恢复与桌面操作，运行 `dotnet run --file tests/Pirsa.cs -c Release` 核对列表范围、目录、失效课件、队列发布和历史。见[本地清单说明](subscriptions/local-manifest-plan.md)和[桌面用例](../design/acceptance.md#本地清单)。

下表保留长期分工。远程订阅和组合下载见[开放资源订阅实施方案](subscriptions/implementation-plan.md)。

| 模块 | 初步边界 |
| --- | --- |
| 账号与信息管理 | 统一管理站点身份、登录状态和凭据。登录完成后恢复发起操作的上下文。 |
| 站点适配与下载策略 | 组合上述站点能力，隔离站点协议和具体执行细节。 |
| 下载任务管理 | 管理队列、调度、暂停、恢复、进度和失败重试。一次提交可包含多个独立重试的文件。 |
| 历史记录 | 记录完成结果、来源和保存位置。再次下载时重新检查权限和资源地址。 |
| 资源库 | 管理收藏和本地清单。清单协议 v1 支持跨站入口编排，按用户确认的公开地址订阅，编辑和读取继续复用本地清单。 |
| 应用设置 | 管理保存目录、命名等通用偏好。优先级从高到低为单文件覆盖、本次统一设置、站点偏好、全局设置、来源默认值。 |

### SLMath 课程清单与 Vimeo 录像

Windows 自包含发布时，[工程文件](../src/VideoDownload/VideoDownload.csproj) 将目标架构的 `WebView2Loader.dll` 放到 `VideoDownload.exe` 旁。[发布脚本](../tools/Publish.ps1) 对照包内 `runtimes/win-x64/native` 下的原生文件核对摘要。仅用 `dotnet run` 可能漏掉发布目录中的加载错误。发布后从成品目录运行，核对 Vimeo 单讲的可用画质和网易登录页能否加载。

[VimeoSite](../src/VideoDownload/Providers/Vimeo/VimeoSite.cs) 认领普通视频页和播放器的单条 HTTPS 链接。清单中的 `player.vimeo.com/video/编号` 通过 IManifestFileSource 离线列出，原清单层级和讲次标题保持不变。直接输入、历史和清单使用同一份 `v1:video:编号` 文件引用。含访问参数的地址不降为裸编号。

清单中的 Vimeo 与 SLMath 录像使用 `DeferSample` 和 `InspectOnDownload`。打开列表、切换画质和提交时不自动查询播放器，直接粘贴单条地址仍先取标题。入队前检查本地选项、路径和冲突，录像大小暂记未知。可主动核对单讲或逐项核对。两类入口各有独立配置组，画质上限支持整批设置和逐项覆盖，沿用各组的偏好和判重规则。执行时按上限选取实际画质，按清单提供的码率和时长估算分段和成品所需空间。

Vimeo 跨任务默认同时下载两份文件，仍受任务并发设置约束。获得文件位置后才解析播放地址，同一时间只解析一讲，传输分段时释放解析位置。播放器要求确认或限流时也停止已在等待解析的请求。登录过期按文件进入待登录，恢复后重新取址。桌面通过 [VimeoPlayer](../src/VideoDownload/Providers/Vimeo/VimeoPlayer.cs) 读取指定播放器的网页响应。账号登录继续使用独立 Edge。解析时按需复验本站会话，临时 InPrivate WebView2 只等待官网加载，不操作验证页面，不播放媒体。主动核对和执行时分别核对播放器编号、时长和默认 CDN 的 AVC 清单。播放清单、音视频分段和跳转均由不带身份的 C# 客户端按共享预算读取。分段并发受单文件设置限制，按清单顺序本地封装。缺少强版本证据的旧分段需确认重下。实验性提取器和 DASH 仍只用于专项测试。

[VimeoProgress](../src/VideoDownload/Providers/Vimeo/VimeoProgress.cs) 每个文件独立汇总并发读取，每 250 毫秒按最近约 5 秒的实际媒体流量采样。复核本地分片不计网速。重试撤销失败尝试的文件字节，同版本刷新后重复核对的分片只计一次。所有轨道和初始化段都有明确范围时才提供总字节数，否则通过现有 `Transfer.Stage` 显示已核对的分片数和比例。分片文字只在本次运行显示，重启继续后按重新核对的结果更新。封装使用最终核对的输入字节数，速度归零。

文件明细直接展示未知大小分段传输的阶段文字，不解析文案。确定进度条和剩余时间只使用已知总字节数。队列按文件等权汇总，已完成与已跳过的文件各计一份，运行中和已暂停文件仅在总字节数明确时计入相应比例。无可计算的进行中或暂停项时显示完成数。参考[并发下载与文件明细](../design/gallery.html#parallel)。

[SlmathSite](../src/VideoDownload/Providers/Slmath/SlmathSite.cs) 通过 `IManifestFileSource` 离线识别清单中的单条录像。地址使用官网讲次页，并附拾流定义的 `#vimeo-数字编号` 片段。同一讲次有多段录像时按编号区分。活动主页继续用作参考网页。普通 Vimeo 链接不由此入口接管。

主动核对与执行时从活动视频或日程接口核对讲次、录像编号和可播放状态，再读取 SLMath 公布的 Vimeo 播放器。访问参数和分段地址只在内存中使用。只接受有时长、无加密的 HLS 点播，按画质上限选 H.264 与 AAC，复用 VimeoTransfer、共享预算及 MediaTools。该路径使用访客权限，服务器拒绝、来源变化或缺少受支持的轨道时停止。播放器给出整秒时长，允许同一秒内的清单精度差异。音画差、断点及发布检查仍独立执行。

批量预览、核对和生成 `综合.md` 时，[ManifestLibrary](../src/VideoDownload/Manifests/ManifestLibrary.cs) 仅复用最近一份独立解析的清单。每次仍检查资源库关联和原文件摘要，不能借用编辑器草稿或已失效版本。使用 `tests/RecommendedDirectory.cs` 复查两类变更。

运行 `dotnet run --file tests/Slmath.cs -c Release` 核对入口绑定和来源限制，使用 `tests/Vimeo.cs` 复查分段、刷新、恢复与本地封装。真实清单复验需分别记录播放器可用、预检通过和队列发布的数量。仅有播放器配置不能证明全部分段可下载。

### 小红书视频笔记

[专属入口、登录与验证](media-extraction/xiaohongshu.md)沿用现有账号、内容选择器和下载队列。仅小红书允许经核对的官网播放器主播放 MP4。分享参数与媒体地址留在内存，历史和任务按笔记 ID 定位。重新分享同一笔记可更新当前应用内的访问上下文。运行 `dotnet run --file tests/Xiaohongshu.cs -c Release` 复查身份隔离、来源变化与续传。

### 钉钉视频试验入口

[钉钉适配器](../src/VideoDownload/Providers/DingTalk/)按直播回放、钉盘文件、会议录制和闪记视频隔离扫码会话。启动时按入口显式启用，默认关闭。遇到授权不明、组织缺失、版本变化或未验证的媒体时停止该项。仅接入 HTTPS 明文分段点播，媒体请求不携带账号信息。复用现有 HLS 解析器、传输预算、媒体工具及队列，断点留在站点工作目录。运行 `tests/DingTalk.cs` 和 `tests/DingTalkDesktop.cs` 复查离线行为。官方页面与真实成品的验证范围见[验收记录](dingtalk/verification.md)。

## 用实际场景核对边界

B 站 V1.0 的实施顺序见 [阶段 A 实施计划](bilibili/phase-a-implementation-plan.md)。构建、离线用例和真实账号待验项见 [阶段 A 验收记录](bilibili/phase-a-verification.md)。新增内容入口的路线与实测见 [阶段 B 实施计划](bilibili/phase-b-implementation-plan.md) 和 [阶段 B 验收记录](bilibili/phase-b-verification.md)。首版解析与传输设计、阶段 0 交付记录见 [Bilibili 下载适配器开发计划（历史）](bilibili/bilibili-download-adapter.md)。

高级下载与性能优化的交付范围、量化验收和技术约定见 [阶段 C 实施计划](bilibili/phase-c-implementation-plan.md) 和 [阶段 C 开发文档](bilibili/phase-c-development.md)。

- **层级变化**。在目录中插入一个仅用于组织的节点，原快捷范围仍指向同一批文件，计数和保存路径保持不变。
- **跨站点会议**。资源库的一场报告可以同时引用视频站点和独立的 PDF。只选公开讲义时，无需登录视频站点。订阅内容变化不改变已提交的任务。

每次开发一个模块时，先用具体场景确认输入、输出、依赖及失败后的行为，再补充代码和验证用例。已确定的决定同步回本文。界面与交互沿用 [设计基准](../design/README.md)、[资源流程](../design/flows.md) 和 [账号流程](../design/accounts.md)。
