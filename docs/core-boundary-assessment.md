# Core 边界评估与重构建议

2026-12-19 · 评估基线 `ad4164b` · Windows / .NET SDK 10.0.303

## 修复进展

**B、C、D 已修复。** 下文保留原评估时的发现、建议与实验，行号对应原基线。后续的 [UI、队列与工作区重构方案](queue-workspace-refactoring.md) 仍为提案，尚未实施。

| 编号 | 本轮结果 |
| --- | --- |
| B | [任务快照](../src/VideoDownload/Core/Workspace.cs#L30-L76) 不保存错误原文或阶段文案，重启按状态和失败类别恢复提示。旧文本在下次保存时移除。B 站未识别的服务端错误仅保留错误码 |
| C | [节点索引](../src/VideoDownload/Core/NodeIds.cs) 校验初始树和动态页。刷新时允许替换原位置，保留静态兄弟。重复位置不能静默改变勾选 |
| D | [解析出口](../src/VideoDownload/Core/InputResolver.cs#L32-L39) 拒绝错误入口，保留原始请求、历史规格及合法的跨站处理与授权 |

修复后边界构建通过，0 警告、0 错误。Protocols 218、InputRouting 54、Regression 107、Desktop 125、GenericMedia 10、PhaseC 17、NetEase 25、YouTube 68、Bimsa 47、Vimeo 34，共 705 条 PASS，0 条 SKIP。另行执行 CatalogPerformance，四轮各 1,000 项，均为 1,050 次模拟请求，清单摘要相同。未使用真实账号。下文第 6 节是修复前的另一组验证，数量不可直接比较。

## 1. 决策摘要

**建议安排一轮小范围修整，继续接入普通站点。暂不整体重构 Core。** 当前最值得投入的是防止三类错误越过公共边界，分别是站点错误原文进入工作区、节点 ID 冲突导致漏选或多选、解析结果改写原入口。没有发现需要重新设计整套资源树、站点协议或队列的证据。

| 决策 | 建议 | 判断依据 |
| --- | --- | --- |
| 现在要修什么 | 优先限制错误信息落盘，再补入口与节点校验 | 三项均已用独立替身复现。站点错误有真实的外部文本来源，后两项需要适配器先违反约定 |
| 现在能否继续接站 | 可沿用现有接口。新适配器合入时补归属、节点唯一性和持久化检查 | Core 能独立编译，未发现按站名、域名、资源键格式或媒体协议分支 |
| 何时调整结构 | 增加第二种提交入口前，集中入队、保存失败回滚和单文件重试。跨站整章下载前补组合目录校验 | 当前窗口可直接写队列状态。组合多个站点时，局部唯一的节点 ID 可能互相覆盖 |
| 哪些先保留 | 单工程、静态注册、现有选择会话分工、强类型输出配置、共享预算及队列发布流程 | 目前新增站点的大部分差异留在站点和基础设施中，拆工程无法解决本次复现的行为问题 |

这里的“侵入”指站点、界面或基础设施替公共流程作决定，或具体实现细节进入公共契约。评估对象是本地源码、工作区结构与回归行为，不包含主机入侵调查或线上账号审计。下文将现有实现、可复现的条件性风险和未来设计建议分开。

## 2. 适配增加后，Core 实际变了多少

以 [工程约定](development.md)、[公共契约](protocol-evolution.md)、[资源树](resource-tree.md)、[登录](authentication.md)和[解析设计](media-extraction/design.md)为准。检查了 Core 全部 19 个 C# 文件，共 2,335 个物理行，沿调用链核对启动注册、各站点实现、基础设施与桌面读写点。工作区已有的开发文档和订阅提案仅作背景，订阅未计入已上线能力。

**选取 `5950e20` 作为对照点**，该次提交已把共享预算、媒体工具、暂存清理移出 Core。其后至 `ad4164b` 共 21 次提交，含文档提交。仅 3 次涉及 Core，累计差异为 8 个文件、增加 286 行、删除 43 行。同期 Providers 增加 3,629 行，Infrastructure 增加 1,268 行、删除 4 行。行数只说明改动落在哪里，风险按实际决策与运行结果判断。

| 触及 Core 的提交 | 公共流程新增的决定 | 评价 |
| --- | --- | --- |
| `6bea499` 网易 | 登录步骤何时挂载网页、等待宿主及取消 | 交互能力合理。会话传递使用具体 Cookie 类型，存在技术耦合 |
| `0b4a8e2` 多站点路由 | 谁能优先认领输入、何时允许兜底、旧记录能否唯一绑定 | 属于公共规则。URL 切分由外部注入，未包含提取器实现 |
| `5fb3ec1` 并发与判重 | 能否延后样本、并行核对、同任务并行下载、跨路径识别既有成品 | 有独立文档样例。需关注站点级开关粒度和分块设置的实际作用范围 |

[启动入口](../src/VideoDownload/App.axaml.cs#L41-L68)实际注册 **5 个下载入口**，分别为哔哩哔哩、BIMSA、网易云课堂、网易公开课、YouTube。[哔哩哔哩注册](../src/VideoDownload/Providers/Bilibili/BiliSite.cs#L10-L19)由扩展方法完成。Vimeo 已注册账号，当前桌面未注册其下载入口。通用兜底没有启用。测试中的替身、独立站点实现和正式桌面能力要分开看。

### 哪些边界仍然有效

| 边界 | 代码证据与判断 |
| --- | --- |
| 依赖方向 | [工程检查](../src/VideoDownload/VideoDownload.csproj#L35-L55)通过。Core 只依赖 .NET 基础库。加入 Infrastructure 后仍独立编译，桌面层也可脱离 Providers 编译。未见 Core 调容器找服务 |
| 路由与授权 | [InputRoutes](../src/VideoDownload/Core/InputRoutes.cs#L15-L95)处理优先级、冲突和候选归属，[WebInputs](../src/VideoDownload/Infrastructure/Network/WebInputs.cs)切分网址。[NodePages](../src/VideoDownload/Core/NodePages.cs#L91-L110)记住真实授权挑战，[Sites.Inspect](../src/VideoDownload/Core/Contracts.cs#L280-L300)按文件处理方回退，队列按原文件引用执行 |
| 树与输出 | [SelectionState](../src/VideoDownload/Core/SelectionState.cs)、[SelectionRecovery](../src/VideoDownload/Core/SelectionRecovery.cs)、[OutputPlanner](../src/VideoDownload/Core/OutputPlanner.cs)分别管理勾选、恢复、成品计划。未见按层数、标题、站点分支。媒体模式、画质上限、章节和容器会影响用户选择与任务身份，有理由留在公共层 |
| 取流与发布 | [YouTube](../src/VideoDownload/Providers/YouTube/YouTubeSite.cs#L121-L154)自行选轨并指定映射，[BIMSA](../src/VideoDownload/Providers/Bimsa/BimsaActivity.cs#L14-L18)自行生成综合资料版本键。[队列](../src/VideoDownload/Core/DownloadQueue.cs#L222-L263)只给策略暂存路径，执行通用文件检查、发布记录与无覆盖移动。未见站点协议、解析器调用或分块断点格式回流 |

**检查的盲区**包括字符串约定、外部文本落盘、单工程里的可变对象写权限、站点反向调用桌面及 Python 脚本。现有构建能证明某些层可独立编译，不能证明每次运行都遵守契约。

## 3. 原基线的三项发现

原报告 A 项已按 2026-12-19 的决定关闭。固定媒体恢复时仅原后缀变化，保留现状，后续检查直接忽略。适用范围见[固定媒体后缀例外](protocol-evolution.md#固定媒体后缀例外)。以下沿用原编号。

### B. 站点异常可穿过队列进入持久化快照 · 优先修复

**已复现写入路径，未发现真实凭据泄露证据。** 临时处理方抛出带虚构 URL 和标记的普通异常，真实队列以失败结束，临时 `workspace.json` 中可读到标记。没有使用用户账号或真实签名地址。

**为什么值得先处理**　如果站点把带临时参数的失败地址附在返回消息里，用户即使从未打开错误详情，只要队列保存失败状态，这段文字就可能随任务保留到下次启动。快照若随后被复制用于排障，原文也会一起被复制。已知的 HTTP 异常已有统一提示，风险集中在未分类异常和直接复制的消息。

[哔哩哔哩 API](../src/VideoDownload/Providers/Bilibili/BiliApi.cs#L180-L192)会把未单独归类的服务端消息拼入异常。[LocalData.Reason](../src/VideoDownload/Core/LocalData.cs#L40-L54)对部分异常进行了转换，其余返回原文。[DownloadQueue](../src/VideoDownload/Core/DownloadQueue.cs#L273-L296)将结果写入 [Entry.Error](../src/VideoDownload/Core/Workspace.cs#L27-L43)，登录和重下异常还直接取消息。[工作区](../src/VideoDownload/Core/Workspace.cs#L143-L158)序列化整个状态。进度的 Stage 同样可持久化，本次标记实验仅覆盖普通异常。

**修正边界**由站点把外部错误映射为可公开的原因。队列对未知异常使用本地安全提示，登录与重下仍按异常类型和授权方决策。区分临时展示信息与允许保存的内容，避免只依靠 URL 正则清洗。稳定引用、规范入口与封面仍由来源保证，按站点补快照断言。

**验收**用虚构的请求参数、响应片段、进度文本和登录错误标记，覆盖保存、重启、重试及归档。快照不得包含测试标记，用户仍能区分登录、重下、网络失败与磁盘不足。

### C. 跨分支重复节点 ID 会让选择范围失真 · 组合目录前修复

**需要适配器先违反全树唯一约定。** 试验目录含左右两支，各有一份不同资源，两份文件的节点 ID 都是 `x`。只选左支时计划为 0 份，预检问题数也为 0。只选右支时计划为 2 份。该样例没有复用资源引用，影响来自节点位置冲突。

**为什么勾左边会漏、勾右边会多**　程序先遍历左支，再遍历右支。两份文件都向同一个 `flags["x"]` 写入勾选状态。只选左边时先写 true，后写 false，生成计划时两份都读到 false。只选右边则都读到 true。即使两份文件由不同站点处理，错误也已在判重前发生。组合目录要区分同一课程在两个章节的两次出现，单纯给 ID 加站名仍会冲突。

[Node 契约](../src/VideoDownload/Core/Contracts.cs#L79-L85)要求 ID 在整棵树内唯一。[NodePages](../src/VideoDownload/Core/NodePages.cs#L57-L74)检查同一父节点下的重复项，无法发现另一分支已有的 ID。[SelectionState.Effective](../src/VideoDownload/Core/SelectionState.cs#L97-L118)以 ID 写入字典，后访问的节点覆盖前一个。[恢复逻辑](../src/VideoDownload/Core/SelectionRecovery.cs#L272-L277)在缺失恢复时还可能因重复键抛错。

**修正边界**由来源生成稳定位置 ID。组合目录按挂载位置隔离子树 ID，同步映射定位、初选和快捷范围，保留原始 `ResourceRef`。公共层检查初始树以及动态页新子树，发布前排除本次被替换的旧子树，避免换号时误报。先增加提交前的完整性检查，阻止错交。避免为每一页重新扫描整棵大树。

**验收**覆盖静态两支同名 ID、分页插入冲突、刷新复用旧 ID、同一资源挂两个不同位置。冲突必须明确报错，合法重复引用应可各自选择。现有站点没有在本轮回归里产生该冲突。

### D. 解析返回值能改写已绑定的入口 · 在接入更多入口前加校验

**需要适配器返回错误归属。** 替身以 `docs` 认领，返回 `Catalog.Site = other`，结果仍为解析成功，甚至无需注册 `other`。[InputResolver](../src/VideoDownload/Core/InputResolver.cs#L24-L43)调用了正确的处理方，但直接接受返回值。[收藏](../src/VideoDownload/UI/Archive.cs#L69-L78)和[提交](../src/VideoDownload/UI/Submission.cs#L287-L297)随后保存目录的站点和来源。[选择页](../src/VideoDownload/UI/Picker.cs#L207-L213)还会按该 ID 直接索引注册表。

**什么时候会影响用户**　例如图书馆入口调用文档站的目录解析器，直接把文档站的目录对象返回。若文档站已注册，收藏按文档站保存，再打开可能跳过图书馆原有的目录和授权上下文。若返回的入口未注册，选择页按该 ID 取站点时可能抛错。实验验证到解析成功为止，后续影响由调用链推断。已经入队的文件仍由自身的处理方执行。

**修正边界**在解析成功出口核对请求入口和 `Catalog.Site`，允许规范化 `Source`。不一致时沿原请求报告失败，不自动改绑或转兜底。允许文件处理方、目录授权方、文件授权方各自独立。避免把入口相等的规则递归套到每份文件上。

**验收**用图书馆目录、文档处理方和校园授权方三个独立 ID 验证正常混合来源。再分别返回未注册入口和另一个已注册入口，均不得写收藏或历史。保留 [InputRouting](../tests/InputRouting.cs) 和 [GenericMedia](../tests/GenericMedia.cs) 的升级与重试用例。

## 4. 已发生的职责交叉与容易误判的地方

| 位置 | 影响与优先级 | 建议 |
| --- | --- | --- |
| **UI 直接写入队列**。[Submission](../src/VideoDownload/UI/Submission.cs#L287-L310)负责组装任务、插入列表、备份偏好、保存失败回滚和成功锁定。[JobDetails](../src/VideoDownload/UI/JobDetails.cs#L243-L251)直接改为 Waiting | 当前最明确的业务职责外移。已有单入口能运行，但另一入口很容易漏做回滚或状态处理 | 下一轮结构调整只收回提交事务和单文件重试，窗口保留确认与展示。先保留现有快照格式和调度器 |
| **设置跨层复用**。[Settings](../src/VideoDownload/Core/Workspace.cs#L88-L109)同时保存主题、工具目录、任务、偏好和传输参数。[界面](../src/VideoDownload/UI/Accounts.cs#L30-L53)的每文件分块数也传给[共享主机限制](../src/VideoDownload/Infrastructure/Network/ConnectionBudget.cs#L23-L31)，[YouTube](../src/VideoDownload/Providers/YouTube/YouTubeTransfer.cs#L35-L47)将其用作文件并发数 | 两种不同维度共用一个值。设 1 时，YouTube 单文件上限为 1，同主机上限最低为 2。设 4 时还会影响其他站点共享的主机预算。[B 站](../src/VideoDownload/Providers/Bilibili/RangeDownload.cs#L123)另有自身策略 | 明确产品意图。若只控制单文件，分离主机预算默认值。若需要联动，说明实际范围并补两种站点同主机的测试。无需马上拆工作区 |
| **跨路径判重与提示**。[OutputHistory](../src/VideoDownload/Core/Inspection.cs#L24-L49)按处理方声明启用。[BIMSA](../src/VideoDownload/Providers/Bimsa/BimsaSite.cs#L51-L55)和 [YouTube](../src/VideoDownload/Providers/YouTube/YouTubeSite.cs#L12-L17)已开启 | [现有约定](protocol-evolution.md#L113)允许跨路径复用。BIMSA 的 PDF、PPTX、Markdown 也会命中，但[设置](../src/VideoDownload/UI/Accounts.cs#L53)和[全跳过提示](../src/VideoDownload/UI/Submission.cs#L199-L212)只写视频。用户可能误判保存结果 | 优先改为“文件”，说明未完成项沿用原队列。仅当同一站点有可复用和不可复用两类产物时，再讨论缩小声明粒度 |
| **登录宿主细节**。[WebLoginPage](../src/VideoDownload/Core/WebLoginPage.cs)包含导航限制、宿主就绪和 CookieContainer | 是公共契约中的浏览器技术耦合。网易使用该能力，独立校园样例也通过。没有具体站点域名或凭据写入任务的逻辑 | 保持现状。若出现第二种不能用该宿主表达的内嵌流程，再拆会话桥接。外部浏览器站点继续由自身策略处理 |
| **工作区与基础设施**。[TemporaryCleanup](../src/VideoDownload/Infrastructure/Storage/TemporaryCleanup.cs#L13-L55)读活跃任务、移除登记并保存快照。[MediaTools](../src/VideoDownload/Infrastructure/Media/MediaTools.cs#L70-L92)读工具目录。[B 站分块](../src/VideoDownload/Providers/Bilibili/RangeDownload.cs#L80-L81)调用 Workspace.CheckDirectory | 外层依赖 Core 符合编译方向，但工具可见整个工作区，清理的状态写入分散在两层。队列直接执行发布 I/O 也是现有设计中明确分配的职责 | 在后续修改清理或存储时收窄读写能力。保留先落盘再清理、同卷发布、崩溃认领和关窗等待。暂不为每个文件操作加接口 |
| **工具验证依赖站点样本**。[App](../src/VideoDownload/App.axaml.cs#L41)注入 YouTube 验证，[界面](../src/VideoDownload/UI/ExternalTools.cs#L45)写明样本，[worker.py](../src/VideoDownload/Infrastructure/Extraction/worker.py#L170-L176)检查具体提取器 | 站点知识出现在 Core 外的工具链。当前配置与提示一致，更换验证样本可能漏改提示 | 若改为多站样本，由组装入口同时提供校验行为与展示说明。无需给 Core 增加提取器概念 |

**判重对照实验**用支持稳定输出的文档处理方，将同一资源以两个不同目标名放进同一批，得到 2 个可提交项。将第一项先放入已暂停队列，再单独提交第二项，即使关闭跳过已下载，也得到 1 个队列命中、0 个可提交项。这与[协议样例](../tests/Protocols.cs#L200-L224)一致。跨站整章下载若承诺每个章节目录都保留独立副本，需要先确定如何展示已有路径、是否允许明确要求新副本。暂不调整默认判重。

## 5. 建议实施顺序和停止条件

| 阶段 | 改动范围 | 完成标志 |
| --- | --- | --- |
| 第一批，修行为 | B 限制异常落盘，D 增加解析出口检查，各自先补失败用例。同步澄清非视频文件的跳过提示 | 新用例由失败转通过，原始入口重试和安全提示不退化，不改变工作区格式 |
| 第二批，守住目录入口 | C 覆盖初始树、动态页、换号替换。补同一来源两次挂载的非本站样例 | 冲突可见且不会错交，合法重复位置仍独立。大型目录性能回归没有明显退化 |
| 第三批，有第二个调用方时再做 | 提交事务与重试移回公共业务入口，收窄 UI 对队列和设置的写权限 | 两个入口共用相同保存和回滚逻辑。模拟保存失败不残留未成功保存的任务、不丢偏好、不误锁选择。单文件重试不启动其他暂停项 |

**到此可停。** 仅增加站点地址规则、媒体协议、新断点或固定文件类型时，预期改动集中在 Providers、必要的共享基础设施、启动注册和测试。如果连续多个站点都要求公共层理解站点键、解析器字段、流协议或特有重试状态，或新增入口无法复用同一提交事务，再评估扩大重构范围。当前不建议拆成多个工程、改为动态插件或把输出配置改成任意参数字典。

对现有订阅提案，首版打开单个来源可以继续走原解析链。整章组合前要单独演练位置命名、目录授权和跨路径判重，尤其是同一资源在两个章节出现、其中一个章节换号后不可见的情形。

## 6. 验证记录与复查方法

`dotnet build -c Release -p:CheckBoundaries=true` 通过，0 警告、0 错误。下表 16 组均正常退出，按控制台以 PASS 开头的行统计，共 **737 条 PASS、0 条 SKIP**。这不是独立场景数或覆盖率。三项探针结果单列，未混入通过数。

| 检查 | PASS 行数 |
| --- | ---: |
| Protocols / InputRouting / GenericMedia | 194 / 50 / 10 |
| Regression / PhaseC / Desktop | 107 / 17 / 125 |
| Bimsa / NetEase / YouTube / Vimeo | 47 / 25 / 68 / 34 |
| ExternalLogin / WebLogin / YouTubeLogin --offline | 2 / 4 / 10 |
| Extraction / ExtractionRelease / ToolUpdates | 29 / 6 / 9 |

在仓库根执行 `dotnet run --file tests/<名称>.cs -c Release`。YouTubeLogin 需追加 `-- --offline`。首次无参调用 YouTubeLogin 和 YouTubePlaylist 均仅触发参数检查。前者已按离线模式重跑通过，后者只提供联网模式，未纳入通过数。WebLogin 使用独立校园样例和 example.org。未验证真实站点账号、线上权限、付费资源或真实播放列表。没有改动应用、既有测试或工作区设置。

差异复查可执行 `git log --oneline 5950e20..ad4164b -- src/VideoDownload/Core` 及 `git diff --stat 5950e20 ad4164b -- src/VideoDownload/Core`。文中行号以本次基线为准。

<details>
<summary>附录 · 修复前基线的独立复现实验和运行方式</summary>

当前版本会在构造重复 ID 的选择会话时直接拒绝非法目录。复验修复请使用 [Protocols.cs](../tests/Protocols.cs) 和 [InputRouting.cs](../tests/InputRouting.cs)。以下代码只用于复现旧基线。

探针只引用边界构建生成的 Core.Check.dll，创建临时工作区，使用虚构来源和模拟异常。它用于观察当前基线，修复后应将断言改为期望行为。将下方 C# 保存为一个空目录中的 Program.cs，同目录新建 Probe.csproj，将 HintPath 改为本地边界构建产物的绝对路径。在该目录执行 `dotnet run -c Release --project Probe.csproj`。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Core.Check">
      <HintPath>仓库根目录/src/VideoDownload/obj/Release/net10.0/Core.Check.dll</HintPath>
    </Reference>
  </ItemGroup>
</Project>
```

```csharp
using VideoDownload.Core;

var dir = Directory.CreateTempSubdirectory("CoreProbe-").FullName;
var sites = new Sites([new Demo()], []);
var data = new LocalData(dir);
var workspace = new Workspace(data);
Catalog Tree(Node root) => new("docs", "sample", "entry", null, root, null, [root.Id], [], []);
Resource FileOf(string key, string ext = "pdf") => new("docs", key, "Doc", ext, "", "", "doc");
Node Leaf(string id, Resource f) => new(id, id) { File = f };
Task<Preflight> Check(Selection s) => Preflight.Check(s, dir, sites, workspace, default);
Job JobFor(Entry e) => new() { Title = "guide", Directory = dir, Files = [e], Source = "sample", Site = "docs" };


// 对照组。相同资源在同批和已有队列中的处理
var doc = FileOf("d");
var a = new Selection(Tree(new("r", "r") { Children = { Leaf("aa", doc), Leaf("bb", doc) } }));
var same = await Check(a);
Console.WriteLine($"same batch ready={same.Ready.Count}");
workspace.Data.SkipDownloaded = false;
workspace.Data.Jobs.Add(JobFor(new(same.Ready[0].Output) { State = Status.Paused }));
var next = await Check(new(Tree(Leaf("bb", doc))));
Console.WriteLine($"paused ready={next.Ready.Count} queued={next.Queued}");
workspace.Data.Jobs.Clear();

// C. 跨分支重复位置
var dup = new Node("root", "root")
{
    Children = {
        new("left", "left") { Children = { Leaf("x", doc) } },
        new("right", "right") { Children = { Leaf("x", FileOf("second")) } }
    }
};
var sel = new Selection(Tree(dup));
sel.Select("left");
Console.WriteLine($"dup left plan={sel.Plan(dir).Count} problems={(await Check(sel)).Problems.Count}");
sel.Select("right");
Console.WriteLine($"dup right plan={sel.Plan(dir).Count}");

// D. 错误入口
var resolver = new InputResolver(sites);
var result = await resolver.Resolve(resolver.Prepare("a").Single(), default);
Console.WriteLine($"input={result.Request.Source.Site} catalog={(result as ResolvedInput)?.Catalog.Site ?? "rejected"}");

// B. 错误提示的落盘路径
var queue = new DownloadQueue(sites, workspace, new Scratch(dir));
var entry = new Entry(same.Ready[0].Output);
queue.Jobs.Add(JobFor(entry));
var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
queue.Changed += () => { if (entry.State == Status.Failed) finished.TrySetResult(); };
queue.Pump();
await finished.Task.WaitAsync(TimeSpan.FromSeconds(4));
var snapshot = File.ReadAllText(data.Location("workspace.json"));
Console.WriteLine($"synthetic error marker saved={snapshot.Contains("AUDIT_MARKER")}");

class Demo : ISite
{
    public string Id => "docs";
    public string Name => "Docs";
    public bool StableOutputs => true;
    public bool Matches(string input) => true;
    public Task<Catalog> Resolve(string input, CancellationToken token) =>
        Task.FromResult(new Catalog("other", "t", "a", null, new Node("r", "r"), null, [], [], []));
    public Task<Availability> Inspect(Resource f, Options o, CancellationToken token) =>
        Task.FromResult(new Availability(Extension: f.Extension));
    public Task Download(Output o, string d, bool a, IProgress<Transfer> p, CancellationToken ct) =>
        throw new InvalidOperationException("test https://example.invalid/?test=AUDIT_MARKER");
}

class Scratch(string dir) : ITemporaryStorage
{
    public bool Busy => false;
    public TemporaryOutput[] PendingCleanup => [];
    public string DirectoryPath(Entry e) => dir;
    public void Prepare(string path) { }
    public Task<(long Bytes, List<string> Errors)> Cleanup(IEnumerable<TemporaryOutput> r, bool delete) =>
        throw new NotSupportedException();
}
```

</details>
