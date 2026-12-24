# 钉钉视频下载 · 代码与离线验收

2026-12-24 · Windows x64 · 应用基线 `62a1eae`。对应[接入调研](investigation.md)和[M0–M8 实施方案](implementation-plan.md)。

**本轮只验代码和离线流程。四类入口默认关闭。** 本地测试使用虚构账号、分享标识、网页响应和媒体服务，真实运行选择器、预检、传输、FFmpeg、FFprobe、队列及工作区。没有登录真实账号、下载钉钉内容或改动本机既有媒体工具。仍需按入口核对真实网页、扫码后的身份、保存权限和媒体，才能决定是否开放。

## 逐项结果

| 入口 | 离线证据 | 真实定位、扫码与权限 | 真实预检、成品与重启 |
| --- | --- | --- | --- |
| P0 直播回放 | 分享片段与房间链接归一。模拟账号过期进入待登录，恢复对应身份后发布 1 个 MP4 | 未测 | 未测 |
| P1-A 群文件、钉盘 | 仅映射能明确定位到空间和文件的预览页。换版阻止旧引用，正常样本发布 1 个 MP4 | 未测 | 未测 |
| P1-B 会议录制 | 整场 2 段发布 2 个 MP4。独立工作区指定第二段只发布这一段。另测首段无权、续页异常和换号后目标消失 | 未测 | 未测 |
| P1-C 闪记 | 有视频时发布 1 个 MP4。明确没有视频时停止，外层拒绝保存时即使子项允许也不能提交 | 未测 | 未测 |

主工作区重新加载后核对 4 条任务、5 个成品和收藏。指定第二段的单独用例另有 1 个成品。所有文件均来自本机生成的短测试画面及静音轨，测试结束后回收。工作区重建和新处理实例验证了当前快照与中断恢复，未进行真实账号跨进程复验。

## M0–M8 的实现与缺口

| 阶段 | 已实现及离线核对 | 待真实样本核对 |
| --- | --- | --- |
| M0 | 每类分别记录证据，提供[交互验收程序](../../tests/DingTalkLive.cs) | 各类至少一份获准保存和一份拒绝的样本，明确个人扫码可用范围 |
| M1 | [链接](../../src/VideoDownload/Providers/DingTalk/DingTalkLinks.cs)、[独立 Edge](../../src/VideoDownload/Providers/DingTalk/DingTalkBrowser.cs)、[账号](../../src/VideoDownload/Providers/DingTalk/DingTalkAccount.cs)。并发登录合并，取消或退出后的迟到响应无效，断网时保留待复验绑定 | 各域的登录标志、会话白名单、官网用户身份、切换组织及重启复验 |
| M2 | [站点](../../src/VideoDownload/Providers/DingTalk/DingTalkSite.cs)为四类入口生成独立规格和稳定引用。逐项复核组织、对象、版本和保存权 | 直播房间与回放对应关系、实际结束状态、角色差异及权限字段 |
| M3 | [传输](../../src/VideoDownload/Providers/DingTalk/DingTalkTransfer.cs)通过合轨 TS 和分轨 fMP4，实跑 H.264 + AAC 封装校验。支持地址过期后重新核权、暂停恢复和重下确认 | 实际播放域名、分片版本证据、限速、失效刷新和长视频 |
| M4 | [启动组装](../../src/VideoDownload/App.axaml.cs)可单独启用直播。复查收藏、登录阻塞、撤权、工具目录恢复和队列发布 | 真实扫码、桌面交互、跨进程下载与发布 |
| M5 | 以空间、文件、组织及版本区分钉盘视频，原件或整片直链不作为后备来源 | 群文件与钉盘对象是否等价，版本号和授权分段流 |
| M6 | 多段选择、单段重开、完整目录与逐项预检。站点加载器的分页由离线数据源验证 | 分享地址、录制状态和接口分页。当前网页解析只接受完整列表，发现后续页或歧义就停止 |
| M7 | 按闪记与媒体 ID 绑定。缺少明确视频、仅有文本或录音时不提交 | 官网视频关联、关联会议不可见和权限继承规则 |
| M8 | 四类混输、独立授权、异常路径、主工作区及单段成品回归。复用既有账号与选择界面 | 各入口线上验收、真实身份和成品记录仍空缺，不计作上线通过 |

## 代码边界

- 应用只增加[钉钉目录](../../src/VideoDownload/Providers/DingTalk/)及启动注册。Core、公共契约、工作区格式、现有站点与媒体工具均未改动。没有新增应用包依赖。
- 一个 `dingtalk` 站点承接四类资源。直播、钉盘、会议、闪记的授权标识分别是 `dingtalk`、`dingtalk-drive`、`dingtalk-meeting`、`dingtalk-minutes`。每类使用应用创建的独立 Edge 环境。Windows 按当前用户保护本地环境标识，浏览器会话由专用 Edge 环境保存。重新扫码会创建新环境，旧分片跨环境复用需要重下确认。
- 浏览器侧只尝试从官网页面返回的目标元数据判断身份和权限。当前会话复验使用登录标识与专用环境，尚未实证账号唯一标识。[响应解析](../../src/VideoDownload/Providers/DingTalk/DingTalkResponses.cs)中的 `corpId`、`canDownload`、`videoList`、`playUrl` 等是**候选字段**，本轮测试数据为人工构造。官网可能使用不同接口、嵌套结构或企业授权。缺少唯一组织或明确的逐项保存权时不交给下载层。
- 直播识别房间与场次，钉盘识别空间与文件，闪记识别记录。会议的 `dingtalk:meeting/<会议编号>[/<录制编号>]` 为应用内部引用。网页 `meeting.dingtalk.com/record` 和 `/recording` 是候选路径，尚未证明为实际分享链接。未接入企业应用密钥、课程目录、群消息枚举或直播录制。
- 仅接受 HTTPS 明文 HLS 点播。清单、子清单和重定向均需符合地址限制。C# 使用共享预算，每文件最多两个并发分片。媒体连接不携带账号 Cookie，FFmpeg 仅接收本地清单。对加密、原件、整片直链和异常重定向停止处理。
- 断点绑定文件键、专用环境、轨道和时间线。复用前校验强 ETag、长度及本地 SHA-256。中断后新实例只补缺失分片。换环境、版本变化、本地损坏或缺少强证据时要求确认重下。工具回滚测试将临时工作区指向缺失目录，再切回原先可用的 FFmpeg / FFprobe，未在系统中替换工具二进制。
- 账号与桌面测试用替身模拟浏览器确认，深色 1280 × 850、浅色 900 × 640 验证取消保留输入、登录后恢复两段会议和等待用户确认。真实 Edge 登录窗口和手动视觉验收仍需单独执行。

## 离线复现

Release 边界构建通过，0 警告、0 错误。对照 `62a1eae` 检查 Core 目录的已跟踪差异和未跟踪文件，两项均为空。表中数字按脚本输出的 PASS 行数统计，包含不同主题下重复执行的场景。

在仓库根目录运行。需要 .NET 10 和本地配套 FFmpeg、FFprobe。默认检查 `%LOCALAPPDATA%\Shiliu\tools\8.1.2`，也可用 `SHILIU_FFMPEG_DIR` 指定已有目录。首次还原 .NET 包需准备相应缓存。

```powershell
dotnet build -c Release -p:CheckBoundaries=true
if ($LASTEXITCODE -ne 0) { throw '边界构建失败' }
foreach ($name in 'DingTalk','DingTalkDesktop','Protocols','QueueWorkspace','InputRouting','ExternalLogin','Regression','Desktop','Vimeo') {
    dotnet run --file "tests/$name.cs" -c Release
    if ($LASTEXITCODE -ne 0) { throw "$name 未通过" }
}
```

| 脚本 | PASS 行数 | 主要覆盖 |
| --- | ---: | --- |
| [DingTalk](../../tests/DingTalk.cs) | 90 | 账号、响应映射、选择、权限、分片、成品、工作区与隐私 |
| [DingTalkDesktop](../../tests/DingTalkDesktop.cs) | 9 | 默认关闭、独立开启、依赖组装和深浅色选择页 |
| Protocols / QueueWorkspace / InputRouting | 236 / 32 / 54 | 协议、队列持久化、路由 |
| ExternalLogin / Regression / Desktop / Vimeo | 2 / 107 / 148 / 54 | 独立登录、媒体工具、通用桌面与复用的 HLS 解析器 |

## 试验开关与后续真实验收

桌面默认不注册钉钉。在开发终端按需设置进程变量，值可由 `live`、`drive`、`meeting`、`minutes` 逗号分隔组合。只启用直播的示例如下。

```powershell
$env:SHILIU_DINGTALK = 'live'
dotnet run --project src/VideoDownload/VideoDownload.csproj -c Release
```

关闭试验可在未设置该变量的新终端启动。关闭单类后已注册的站点仍保留已识别链接的归属，禁用的类别不改道。全部关闭后旧任务沿用应用的原处理方不可用流程。试验开关不会清除会话，需清理时先在对应账号入口退出。

后续真实验收在本机交互终端运行 `dotnet run --file tests/DingTalkLive.cs -c Release`。默认只检查登录、目录和预检，真实分享页在程序提示后输入。脚本拒绝重定向输入。仅在获准保存的测试内容上使用 `-- --download`，指定测试目录并输入 `YES` 后才入队。程序使用独立临时工作区，退出时注销本次绑定。记录各入口成功数量与拒绝原因，无需保存 Cookie、完整链接、原始响应或播放签名。
