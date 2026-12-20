# Core 重构后边界与回归评估

评估对象为 `ad4164b..c691602` 的 5 个提交，含 `a523f32` 的入口、节点和快照修正，以及后续队列、工作区重构。对照[上次评估](core-boundary-assessment.md)、[重构方案](queue-workspace-refactoring.md)、[公共契约](protocol-evolution.md)和[资源树约定](resource-tree.md)。两个版本均从 Git 导出独立副本做对照。未提交的订阅设计不在本次范围内。

## 修复结论

**5 项均已修复并加入正式回归。** 以首次发布为准，历史提交只用于确认问题引入的时间。R1–R3 由重构引入，G1、G2 是重构前已存在的功能缺口。原评估和修复均使用临时工作区，无需已有用户数据。

| 编号 | 复现场景 | 当前行为与回归 |
| --- | --- | --- |
| R1 | 两个独立加载器换号后从 A/x、B/y 变成 A/y、B/x。之前互相占用旧位置，两支均报重复，重试仍失败 | [失效时解除旧页的位置占用](../src/VideoDownload/Core/NodePages.cs#L44)，按[节点实例](../src/VideoDownload/Core/SelectionState.cs#L97)区分恢复行与新行。[独立书架样例](../tests/Protocols.cs#L108)覆盖互换、单支失败、同身份真实冲突、重试、单文件与整枝分别恢复 |
| R2 | 同任务两份文件全部暂停，明细重试一份后点全部继续，另一份仍暂停 | [队列按文件记录批量暂停](../src/VideoDownload/Core/QueueCommands.cs#L99)，独立运行的同任务文件不阻止继续。[桌面样例](../tests/Desktop.cs#L76)验证单槽等待和双槽补位，[快照测试](../tests/QueueWorkspace.cs#L63)验证手动暂停隔离、保存失败回滚和重启恢复 |
| R3 | 仅有运行项时点全部暂停，等取消完成后按钮仍保留暂停动作 | [批量按钮](../src/VideoDownload/UI/QueueView.cs#L191)监听状态变化，取消期间禁用，完成后同步图标、文字、无障碍名称与操作。[桌面样例](../tests/Desktop.cs#L76)无需切换页面即可继续 |
| G1 | 预检跳过 A，确认另存 B 期间移走 A，原流程仍只提交 B | [预检](../src/VideoDownload/Core/Preflight.cs#L11)在内存保留跳过依据，[提交](../src/VideoDownload/Core/QueueCommands.cs#L14)按最新成品与队列复核，失效返回 Stale，不锁定选择。[文档样例](../tests/Protocols.cs#L324)覆盖成品移走、队列项跳过及命中有效的提交 |
| G2 | 占用 workspace.json.new，继续或重试时保存失败，原界面无反馈 | [队列](../src/VideoDownload/UI/QueueView.cs#L97)与[明细](../src/VideoDownload/UI/JobDetails.cs#L188)订阅相同的存储错误，恢复后自动清空。[紧凑窗口回归](../tests/Desktop.cs#L100)验证失败提示、状态回滚及解除占用后重试 |

## 首发格式与清理范围

| 清理项 | 当前规则 |
| --- | --- |
| [任务与收藏](../src/VideoDownload/Core/Jobs.cs) | Site 必填。[收藏](../src/VideoDownload/Core/BookmarkLibrary.cs)直接比较入口和规范来源，不再按原始地址推断。新输入仍走本地路由 |
| [已下载判重](../src/VideoDownload/Core/Inspection.cs#L24) | 文件长度和最后写入时间必须同时匹配。移除缺时间戳时仅凭长度跳过的分支 |
| [媒体画质](../src/VideoDownload/Core/MediaProfile.cs#L14) | 工作区使用必填 QualityLimit，取消 MaxHeight 别名。字段缺失不能静默改为最佳画质 |
| [工作区](../src/VideoDownload/Infrastructure/Storage/WorkspaceFile.cs) | 使用当前格式生成并重读快照，无旧格式迁移。反序列化失败时原文件备份到同目录，应用从空工作区开始。当前任务重启、错误原文隔离、发布认领、清理登记仍保留 |
| [B 站传输](../src/VideoDownload/Providers/Bilibili/BiliTransfer.cs) | 只读取当前 V2 断点，分块必须提供实际块长。缺失布局或版本不符时保留现场并要求确认重下。[分块回归](../tests/PhaseC.cs#L40)覆盖两种拒绝以及切换策略后的有效恢复 |
| [媒体工具](../src/VideoDownload/Infrastructure/Media/MediaTools.cs#L58) | 删除应用旁 tool 目录回退，保留指定路径、便携 tools/ffmpeg 和系统对应的自动查找。独立解析工具更新、回滚及站点仍支持的 URL 不受影响 |

## 依赖边界

| 检查面 | 结论与依据 |
| --- | --- |
| 编译依赖与组装 | [工程边界构建](../src/VideoDownload/VideoDownload.csproj#L35)通过。Core 可仅用 .NET 基础库编译，加入基础设施和桌面后仍可脱离 Providers 编译。[启动入口](../src/VideoDownload/App.axaml.cs#L35)注入工作区、磁盘、暂存及工具能力。源码检查未见 Core 调容器或适配器反向引用窗口。 |
| 站点输入与身份 | [InputRoutes](../src/VideoDownload/Core/InputRoutes.cs#L35)依据注册角色和认领结果路由，网页切分由外部注入。[InputResolver](../src/VideoDownload/Core/InputResolver.cs#L32)拒绝改写入口，队列按文件处理方执行，登录仍按实际授权方解除。未发现已认领失败改走兜底。 |
| 目录、媒体与发布 | [选择状态](../src/VideoDownload/Core/SelectionState.cs#L85)按节点和资源引用计算，未见按标题、层数、站点键格式分支。[检查与判重](../src/VideoDownload/Core/Inspection.cs#L24)读取能力标志。选轨、取流与断点留在站点，队列负责[本地发布与中断认领](../src/VideoDownload/Core/DownloadQueue.cs#L148)。 |
| 窗口与队列 | [提交页](../src/VideoDownload/UI/Submission.cs#L280)交出原会话与清单。[队列命令](../src/VideoDownload/Core/QueueCommands.cs#L8)负责核对、构造任务、保存、失败回滚与成功锁定。单文件重试校验任务和文件 ID，重下需显式确认范围。窗口仍负责触发调度与展示结果。 |
| 快照与存储 | [任务模型](../src/VideoDownload/Core/Jobs.cs#L31)只保存本地失败分类、数值进度和恢复能力，错误原文不落盘，阶段文本置空。当前快照往返、损坏备份及提交回滚通过。[WorkspaceFile](../src/VideoDownload/Infrastructure/Storage/WorkspaceFile.cs)、[OutputStorage](../src/VideoDownload/Infrastructure/Storage/OutputStorage.cs)、[TemporaryDirectory](../src/VideoDownload/Infrastructure/Storage/TemporaryDirectory.cs)承担具体 I/O。[MediaTools](../src/VideoDownload/Infrastructure/Media/MediaTools.cs#L42)只读取工具设置。 |

### 仍需看守的边界

- **窗口仍有能力绕过队列。** [IUserWorkspace](../src/VideoDownload/Core/OutputContext.cs#L24)继承带有任务列表的接口。列表只读，但 [Job.Files、Entry.State 和 Output](../src/VideoDownload/Core/Jobs.cs#L30)仍可修改，[IOutputPreferences](../src/VideoDownload/Core/Preferences.cs#L22)直接返回可变字典。[专项检查](../tests/QueueWorkspace.cs#L17)依赖源码正则，换个变量名或调用 `job.Files.Clear()` 就可能漏检。当前未发现窗口实际这样做。第二个写入入口出现前，建议优先限制这些写路径，或用语义分析检查赋值目标。
- **调度依赖宿主串行执行。** [DownloadQueue](../src/VideoDownload/Core/DownloadQueue.cs#L5)依赖调用上下文串行更新，[MainWindow](../src/VideoDownload/MainWindow.cs#L101)在状态变化后投递 Pump。当前窗口满足前提。未来后台调用者不能假设队列可从任意线程并发调用。“能否继续”与“实际恢复哪些文件”已共用队列规则。
- **已有设置含义交叉。** [每文件分块数](../src/VideoDownload/UI/Accounts.cs#L30)同时传给[共享主机预算](../src/VideoDownload/Infrastructure/Network/ConnectionBudget.cs#L24)和 [YouTube 单文件传输](../src/VideoDownload/Providers/YouTube/YouTubeTransfer.cs#L35)。设为 1 时两处上限分别为 2 和 1。[跳过同规格视频](../src/VideoDownload/UI/Accounts.cs#L55)实际也适用于 [BIMSA](../src/VideoDownload/Providers/Bimsa/BimsaSite.cs#L55) 的文档。建议说明联动范围，将跳过提示统一为“文件”。
- **表现与技术细节仍有少量耦合。** Core 保存主题偏好，提供本地化错误提示，[WebLoginPage](../src/VideoDownload/Core/WebLoginPage.cs)暴露浏览器会话类型。这些接口没有包含具体窗口或站点规则。单凭这些细节不建议扩大重构。

## 修复后验证

Windows，.NET SDK 10.0.303，Release。构建使用 `dotnet build -c Release -p:CheckBoundaries=true`，离线回归使用 `dotnet run --file tests/<名称>.cs -c Release`。媒体回归通过 SHILIU_FFMPEG_DIR 指向现有发布目录的 FFmpeg 与 FFprobe。

共运行 17 组离线回归。15 组共输出 802 条 PASS，无 SKIP。另两组分别核对清单与文件摘要。重复运行的结果未计入总数。

| 检查 | 结果 |
| --- | --- |
| Release 边界构建 | 0 警告、0 错误，Core 独立编译及去掉站点实现后的编译均通过 |
| 工作区、协议、入口与桌面 | QueueWorkspace 25、Protocols 228、InputRouting 54、Desktop 134 |
| 站点、队列与媒体 | Regression 107、PhaseC 19、NetEase 25、Bimsa 47、YouTube 68、Vimeo 34、GenericMedia 10 |
| 解析工具与登录 | Extraction 29、ToolUpdates 10、ExternalLogin 2、YouTubeLogin 10。ToolUpdates 传入现有便携目录 `output/releases/Shiliu-win-x64/tools/extraction`，YouTubeLogin 使用 `--offline` |
| 大型目录与本地 HTTP 传输 | CatalogPerformance 4 轮均为 1050 次请求，清单摘要相同。Throughput 限速和不限速各 4 轮，每轮 256 MiB，全部通过 SHA-256 校验 |

**两处偶发失败与复测。** [跨站清理](../tests/Protocols.cs#L1516)和[网易双站发布](../tests/NetEase.cs#L149)在控制台环境中出现过偶发断言失败。桌面端在同一上下文串行推进队列，原测试允许并发读取状态。例如下载结束后，运行占用已释放、清理尚未登记时，另一线程可能提前读到空闲。两个样例现将队列操作和异步续体放在同一串行调度器上，传输与磁盘操作仍在后台执行。保留关闭等待、磁盘登记清空、双站发布与成品存在性断言，调整后各连续通过 15 轮。未确认生产环境存在相同故障，未改变生产清理逻辑。

未使用真实账号、付费内容或在线站点进行端到端验收。界面验证使用 Avalonia Headless，未执行完整人工视觉验收。
