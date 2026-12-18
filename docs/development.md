# 工程开发模式

## 已确定的约定

全应用使用一个 [VideoDownload.csproj](../src/VideoDownload/VideoDownload.csproj)。模块用目录和命名空间区分。公共模型与调度在 [Core](../src/VideoDownload/Core/)，网络预算、暂存和媒体工具在 [Infrastructure](../src/VideoDownload/Infrastructure/)，具体平台在 [Providers](../src/VideoDownload/Providers/)，窗口与页面交互在 [UI](../src/VideoDownload/UI/)。

### 对象创建与依赖方向

1. [Program.cs](../src/VideoDownload/Program.cs) 启动 Avalonia。[App.axaml.cs](../src/VideoDownload/App.axaml.cs) 是依赖组装入口，使用 Microsoft.Extensions.DependencyInjection 静态注册实现，创建主窗口，退出时释放容器。
2. 调用方定义自己需要的能力，通过构造函数接收依赖。站点实现依赖这些约定，公共业务逻辑无需引用具体站点。容器只在组装入口使用，不向业务类或视图模型传递 `IServiceProvider`。
3. 普通数据对象可以直接创建。只在需要替换实现或隔离模块时定义接口。站点会话、工作区和调度器随应用存活，选择会话、一次登录和单文件传输只保留到对应操作结束。

### 沿一次下载阅读代码

1. [公共契约](../src/VideoDownload/Core/Contracts.cs)中的 `Sites` 汇集所有 `ISite` 和可选的 `IAuthProvider`。[InputResolver](../src/VideoDownload/Core/InputResolver.cs) 由启动入口注入，保留提取方和历史规格。URL、资源库新增、历史重开和单条重试都经该入口。首次解析和单条重试共用同一请求，最新结果决定是否登录和登录到哪里。站点将入口位置、默认勾选、快捷范围和目录规则放进 `Catalog`。
2. [选择器](../src/VideoDownload/UI/Picker.cs)对 URL 和资源库使用同一入口。[Selection](../src/VideoDownload/Core/Selection.cs) 按树上的继承与例外计算勾选，按文件生成保存预览。附件和正文可分别重试。
3. [提交](../src/VideoDownload/UI/Submission.cs)先补全所选分支，再交给 [Preflight](../src/VideoDownload/Core/Preflight.cs) 核对可用性、重名、重复任务与可用空间。[账号交互](../src/VideoDownload/UI/Accounts.cs)保留选择会话，登录完成后更新可用选项。
4. [DownloadQueue](../src/VideoDownload/Core/DownloadQueue.cs) 负责调度、取消和最终发布。[Workspace](../src/VideoDownload/Core/Workspace.cs) 保存稳定引用、输出意图及任务状态。重启后中断项等待手动继续。
5. 站点只向暂存位置写入，调用 [MediaTools](../src/VideoDownload/Infrastructure/Media/MediaTools.cs) 处理本地媒体。站点策略决定可复用哪些输入，公共队列收到成功结果后才发布文件并归档。

[DownloadQueue](../src/VideoDownload/Core/DownloadQueue.cs) 发布前保存已校验成品的长度与 SHA-256。若进程在移动文件后、保存队列状态前退出，继续任务时可以认领与发布记录完全匹配的成品。普通目标重名走冲突处理。队列状态保存成功后清理该文件的暂存目录。

[文件明细](../src/VideoDownload/UI/JobDetails.cs) 从任务保存的成品路径构建目录树，相同目录合并展示。队列状态变更时更新可见行，下载中的字节进度复用窗口定时器刷新。明细不解析站点数据，也不扫描暂存目录。每个媒体文件开始时由 MediaTools 确定工具目录，合并和校验使用同一次解析的结果。

### 共享预算、清理与选择性能

[Bandwidth](../src/VideoDownload/Infrastructure/Network/Bandwidth.cs) 由应用单例提供。窗口初始化和设置修改时应用并发与总限速。网络策略通过构造函数接收同一个 `ITransferBudget`，按响应流申请主机配额、按实际字节计费。站点可降低自身并发。队列按 [JobRotation](../src/VideoDownload/Core/JobRotation.cs) 轮转，每个任务一次只生成一个输出。播放协议、分块大小、源的版本校验和重试策略留在站点内部。媒体工具在每个外部进程执行期间持有独立处理槽。

完成、跳过或移除未完成文件后，队列把待清理记录与状态一起保存。记录由输出 ID 和目标文件路径组成，私有目录统一由 [TemporaryDirectory](../src/VideoDownload/Infrastructure/Storage/TemporaryDirectory.cs) 推导。队列通过 [ITemporaryStorage](../src/VideoDownload/Core/ITemporaryStorage.cs) 定位暂存并等待清理退出。快照保存成功且登记清理占用后即可通知调度补位。设置和队列共用 [TemporaryCleanup](../src/VideoDownload/Infrastructure/Storage/TemporaryCleanup.cs)，清理时复查活跃引用、目录边界和链接。清理失败时保留登记，用户可在设置中核对和重试。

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

执行 `dotnet build -c Release -p:CheckBoundaries=true` 可验证依赖方向。工程先独立编译 Core，再加入 Infrastructure，两次仅引用 .NET 基础库。最后加入窗口和 UI，三次均排除 Providers 和组装入口。该检查捕获编译依赖。对于依赖某个站点的标识、文案或目录形态的隐含规则，仍需用不同来源的回归样本检查。

当前采用编译期已知的站点实现，在启动时显式注册。动态插件和通用下载器均暂缓，站点策略不需要预先适配统一的执行器。用户只选择下载结果。

### 资源树与流程边界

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

`Resource` 保留类型、计数、候选和预览能力。`Output.File` 只保留 `ResourceRef(Site, Key)`。预检从当前节点读取能力，队列和历史使用稳定引用、路径和有效规格。格式、容器标识与正画质上限为组内选项，共用 `Output.OptionScope`。全局偏好不传播组内值。历史与单文件覆盖遇到跨组或作用域缺失时，即使标识相同也要确认。固定文件、指定格式和指定容器还要按成品后缀比较，忽略文件名、目录和后缀大小写。登录或重开后，单文件意图与当前规格存在差异时，预检隔离该文件并展示差异。接受变化只更新选择会话，下一次提交重新核对。

## 模块边界与后续讨论

下表保留长期分工。首版资源库先保存本地来源，远程订阅与交换格式留待单独讨论。

| 模块 | 初步边界 |
| --- | --- |
| 账号与信息管理 | 统一管理站点身份、登录状态和凭据。登录完成后恢复发起操作的上下文。 |
| 站点适配与下载策略 | 组合上述站点能力，隔离站点协议和具体执行细节。 |
| 下载任务管理 | 管理队列、调度、暂停、恢复、进度和失败重试。一次提交可包含多个独立重试的文件。 |
| 历史记录 | 记录完成结果、来源和保存位置。再次下载时重新检查权限和资源地址。 |
| 资源库 | 组织目录、订阅和跨站点资源。统一交换格式待定，优先讨论稳定标识、层级、来源与元数据。 |
| 应用设置 | 管理保存目录、命名等通用偏好。优先级从高到低为单文件覆盖、本次统一设置、站点偏好、全局设置、来源默认值。 |

## 用实际场景核对边界

B 站 V1.0 的实施顺序见 [阶段 A 实施计划](bilibili/phase-a-implementation-plan.md)。构建、离线用例和真实账号待验项见 [阶段 A 验收记录](bilibili/phase-a-verification.md)。新增内容入口的路线与实测见 [阶段 B 实施计划](bilibili/phase-b-implementation-plan.md) 和 [阶段 B 验收记录](bilibili/phase-b-verification.md)。首版解析与传输设计、阶段 0 交付记录见 [Bilibili 下载适配器开发计划（历史）](bilibili/bilibili-download-adapter.md)。

高级下载与性能优化的交付范围、量化验收和技术约定见 [阶段 C 实施计划](bilibili/phase-c-implementation-plan.md) 和 [阶段 C 开发文档](bilibili/phase-c-development.md)。

- **层级变化**。在目录中插入一个仅用于组织的节点，原快捷范围仍指向同一批文件，计数和保存路径保持不变。
- **跨站点会议**。资源库的一场报告可以同时引用视频站点和独立的 PDF。只选公开讲义时，无需登录视频站点。订阅内容变化不改变已提交的任务。

每次开发一个模块时，先用具体场景确认输入、输出、依赖及失败后的行为，再补充代码和验证用例。已确定的决定同步回本文。界面与交互沿用 [设计基准](../design/README.md)、[资源流程](../design/flows.md) 和 [账号流程](../design/accounts.md)。
