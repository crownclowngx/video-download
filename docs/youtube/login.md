# YouTube 桌面登录与权限恢复

2026-12-23 · Windows x64 · Edge · Microsoft.Playwright 1.65.2 · yt-dlp 2026.12.12 · EJS 0.9.0

## 使用与退出

在设置中选择 YouTube 登录。拾流为本次操作创建独立的 Edge 窗口。请在官网自行登录，不启用同步或保存密码。关闭该窗口后拾流复验身份。取消、超时或复验失败不替换原账号。登录有效也要逐次核对目标权限。人机验证与网络错误均不触发强制退出。当前账号没有权限时提示核对授权，避免反复请求登录。

专用环境位于 `%LOCALAPPDATA%\Shiliu\youtube-login\<随机标识>`。默认仅在用户主动登录或重新登录时打开，交互中没有调试端口。关窗后用 Playwright 离线重开，仅读取官网根路径适用的本站会话白名单。交接到有效项后保留专属浏览器数据，供下次官网确认使用。不会打开用户日常使用的浏览器配置。若本机原本只有加密快照，首次进入新版专属窗口时仍可能需要登录。发布需保留 Playwright 驱动文件和本机 Edge。

只有未过期的持久项经 Windows 当前用户 DPAPI 保护并原子保存到 `%LOCALAPPDATA%\Shiliu\youtube.session`。关闭应用保留身份。在设置中退出账号会取消旧会话的在途验证和授权解析，清除活动与隔离密文，并清理带本应用标记的专属浏览器数据。文件被占用时下次启动重试清理。退出不会撤销其他设备的官网登录，也不删除已完成文件。已取得的短期播放地址不作为持久授权保存。

## 轮换和复验

关闭窗口后，日常请求只使用本站会话快照。[yt-dlp 的 YouTube 说明](https://github.com/yt-dlp/yt-dlp/wiki/Extractors#exporting-youtube-cookies)提到浏览器标签页会轮换凭据。拾流默认不在后台重开浏览器。官网是否返回可用更新取决于实际响应。

1. 在登录、重开和需要复验时，由 C# 请求固定的官网首页。只在响应明确为已登录时处理其 `Set-Cookie`。仅接受既有名称白名单、官网域及根路径，拒绝分区项，忽略其他站点和解析进程的更新。新值继续限定在 `www.youtube.com`。按服务端有效期替换或删除，Max-Age 优先，没有期限的项只保留在内存中。
2. 轮换成功后，当前账号原子写入有期限的加密快照。退出和换号使旧验证失效。并发核对共用一次成功复验，普通解析最多复用 10 分钟，最早到期项提前终止复用。每份内容仍需独立核对权限，明确拒绝时立即复验。
3. 首次收到明确的未登录结果后暂停新的授权，间隔 5 秒再请求一次。两次均明确未登录时将尚未过期的密文隔离至 `youtube.session.suspended`，重启也不会使用。设置显示「需要官网确认」，重新登录成功后清理隔离密文。无本地有效项、官网删除全部会话项或用户主动退出时清除快照。网络异常、状态矛盾、人机验证、内容无权和工具无法识别身份均不据此清除密文。
4. 下载期间若遇人机验证或解析器无法确认身份，请在设置中打开本站专属窗口，确认后手动继续暂停项。站点限流时稍后手动继续，单项需要登录时沿用队列的待登录流程。

## 登录与解析诊断

本机诊断文件为 `%LOCALAPPDATA%\Shiliu\youtube-login.jsonl`，达到 256 KiB 后下次写入时滚动一次，只保留一份 `.previous`。日志只写固定分类、UTC 时间、耗时、HTTP 状态和汇总计数。没有凭据名称或值、账号标识、视频编号、链接、页面或异常原文。文件被占用时允许丢失记录。诊断不触发网络请求、浏览器启动或重试。

在仓库根目录用 PowerShell 7 运行[只读脚本](../../tools/YouTubeDiagnostics.ps1)。它按上期、当期顺序读取本机日志并显示本地时间。默认显示最近 40 行。缺少时间依据或字段时留空。

```powershell
./tools/YouTubeDiagnostics.ps1 -IssuesOnly
./tools/YouTubeDiagnostics.ps1 -Last 60
./tools/YouTubeDiagnostics.ps1 -PassThru -Last 200 |
    Where-Object Reason -In 'Rotated','Verified' |
    Format-Table Local,Request,SinceLogin,Updates,Added,ValueChanged,ExpiryOnly,Removed
```

1. 找到异常时间和 `Request`，再看相邻的同号记录。脚本将 `StoreOpened` 出现次数与实例内的 `sequence` 合并显示，序号只用于一次运行内的关联。`operation` 区分手动登录、独立复验、单条解析、预检、下载取址和列表。并发恢复由发起请求记录结果，加入者另记 `RecoveryJoined`。
2. 官网复验看 `Home` 或 `RecoveryHome`。核对 `attempt`、`http`、`elapsedMs`。首次明确未登录记 `Negative`，5 秒后第二次仍未登录记 `NegativeConfirmed`，隔离后记 `ConfirmationRequired`。复用刚通过的结果只记 `VerificationReused`。
3. 解析看 `Extract` 的 `access`。同一请求先隔离、再出现 `RecoveryDisabled` 和 `Guest / Challenge`，说明访客解析遇到人机验证。`Signed / Challenge` 表示带授权解析遇到验证。官网直接出现 `Challenge` 时，验证发生在取授权之前。`Extracted` 仅说明解析器已返回，成品仍看队列。
4. `updates` 是通过筛选的响应项数。对同名更新取最终结果，分别记录新增 `added`、值变化 `valueChanged`、仅期限变化 `expiryOnly` 和移除 `removed`。这些数字之和可能小于 `updates`。`Rotated` 说明处理了变化，`SnapshotSaved` 说明持久快照已写入，二者都不能证明服务端延长了会话。
5. `mode` 标明恢复模式。隔离后检查 `RecoveryDisabled`（未启用）、`RecoveryUnbound`（无绑定）、`RecoveryBindingInvalid`（绑定无法核对）、`RecoveryIneligible`（状态不允许）、`RecoveryProfileMismatch`（专用环境不匹配）或 `RecoveryCooldown`（冷却中）。已开始时依次检查 `BrowserReopened`、恢复复验、`RecoveryVerified`、`RecoveryRequestSucceeded`。

### 验证是否在登录约两小时后失效

12 月 19 日和 24 日有两轮从 `LoggedIn` 到首次 `Negative` 分别为 2:01:36 和 2:04:20。样本不足以确定固定期限。让日常任务自然运行，保留跨重启记录。对每次首次否定核对以下数据。

- `SinceLogin` 从最近一次记录的手动登录算起，`SinceCheck` 从此前最近一次官网复验成功（`Verified` 或 `Rotated`）算起。两者均以时、分、秒显示。实际失效时间只能定位在最后成功和首次否定之间。若中间发生自动恢复，另看 `RecoveryVerified` 时间。
- 比较失效前几次的净变化和落盘结果。同时记录超过两小时仍成功的样本，区分持续使用与长时间空闲。一次否定后复查成功、网络异常或人机验证要分别统计。
- 仅在明确启用试验后验证专用 Edge 能否恢复，分别记录候选身份通过和原请求成功。已有日志不足以判断浏览器重开前是否仍处于登录状态。

### 基础事件

| 事件 | 含义 |
|---|---|
| Missing / RestoreFailed / Restored | 文件缺失、读取或解密失败、成功恢复待复验 |
| Negative / ConfirmationRequired | 首次未登录、复查仍未登录后隔离 |
| LocalExpired / NoPersistentCookies / Logout | 无有效项、仅剩内存项、用户退出 |
| NetworkError / Uncertain / Challenge | 网络或 HTTP 异常、官网结果不明确、人机验证 |
| Denied / ToolUnverified / SaveFailed | 内容无权、解析器未确认身份、保存失败 |

## 定时刷新试验

先关闭已运行的拾流，双击发布目录中的「启用 YouTube 定时刷新.cmd」，在设置中手动打开一次专用 Edge，确认登录的账号和频道后关闭窗口。脚本只给本次应用进程设置 `SHILIU_YOUTUBE_RECOVERY=scheduled`。以后仍用该脚本启动。直接运行 VideoDownload.exe 默认关闭试验。切换模式后重新手动绑定。

12 月 24 日的两次异常分别出现在手动采集约 124 和 123 分钟后，其中一次是官网明确未登录，一次是授权解析遇到人机验证。110 分钟是试验间隔，尚未验证能否防止这两类异常。

- 手动绑定后，设置显示「已验证 · 定时刷新已开启」。拾流运行期间每 110 分钟在后台短暂重开专用 Edge 访问 YouTube 首页，读取本站白名单会话后关闭。浏览器和独立官网复验都确认原账号和频道后才替换加密快照并重新计时。普通复验与 Cookie 轮换不推迟采集。
- **重启后等首次下载**。旧会话通过启动复验时显示「已验证 · 首次下载时刷新」。即使隔夜，启动、浏览目录、预检和等待下载空位也不会启动 Edge。第一条 YouTube 下载实际取址前刷新一次，之后重新计时。若旧会话已被官网连续两次明确判定未登录，下载时只允许对仍有匹配绑定的隔离快照尝试一次专用环境恢复。不会重用已隔离的凭据。
- **下载解析要求验证**。带身份的取址返回 `Challenge` 时，尝试刷新并重试同一条取址一次。一次取址最多打开一次 Edge，若已在首次下载时刷新或已恢复过，仍遇验证就直接停止。访客、权限拒绝、限流、身份不明和官网实际要求人工操作都不触发该重试。没有自动填写表单、处理验证码或人脸验证的动作。复验失败或再次遇到验证，沿用站点暂停提示，需确认后手动继续。
- 退出账号、手动登录或关应用会取消本轮。诊断中 `FirstDownloadRefresh` 和 `ChallengeRefresh` 分别标记首次下载和解析要求验证，均在同一次 `Download` 操作内。重试原请求看 `attempt=2`。隔离后的恢复看 `RecoveryStarted`、`RecoveryVerified` 和 `RecoveryRequestSucceeded`。
- 运行 `./tools/YouTubeDiagnostics.ps1`，首次确认后找 `RecoveryBound`。定时操作为 `ScheduledRefresh`，依次核对 `RefreshStarted`、`BrowserReopened`、官网复验和 `RefreshSaved`。停止或取消看 `RefreshStopped`、`RefreshCancelled`。后续带身份的解析是否成功另看 `Signed / Extracted`。脚本中的 `SinceLogin` 仍从手动采集算起。

## 按需恢复试验

2026-12-24 · 尚未发布。详见[方案与真实验收条件](session-recovery-plan.md)。试验没有常驻进程、定时器或自动提交登录表单。仅在获准测试的应用进程启动时设置 `SHILIU_YOUTUBE_RECOVERY`，不要修改系统级环境。未设或未知值均为关闭，和原来一样由用户确认。应用启动时只验证已有快照。

| 模式 | 发生在专用 Edge 内的动作 |
|---|---|
| `offline` | 离线重开既有目录，取出当前白名单会话。应用本身仍需联网复验官网 |
| `online` | 从离线启动，按需短暂访问 YouTube 首页检查已有会话。页面正常加载可能改变专用浏览器数据。遇到验证、跳转或账号不确定时不代为操作 |

1. 在选定模式下通过设置手动登录一次。仅当官网确认且有明确的身份依据时创建 `youtube.recovery` 绑定。该文件与活动会话一样受当前 Windows 用户 DPAPI 保护，关联模式、专用目录、官网配置的完整身份上下文、密文摘要和一次恢复状态。切换模式须重新手动绑定。应用启动不从旧快照或已有目录推断授权。
2. 官网连续两次明确未登录且原持久项仍在有效期内，才允许下一次解析在原请求内重开。只使用对应隔离密文的摘要校验绑定，绝不重新签发隔离凭据。普通丢失、首次访客、权限拒绝、网络故障、限流和人机验证均不触发。浏览器未被授权时保持既有访客逻辑。
3. 并发调用共享一次恢复，预算 30 秒。最后一个等待者取消、手动登录、退出或关闭时取消本轮。临时故障冷却 15 分钟，期间不再启动浏览器，无定时重试。只在后续请求到达时复查资格。身份不符、保存不完整或恢复后立即再次失效需手动确认。退出先撤销资格，若专用环境正被使用，等释放或下次启动完成清理。
4. 官网独立复验必须认可候选。联网模式额外核对浏览器首页的身份。新会话最多重放一次原只读请求，继续核对文件权限和规格。手动暂停、验证暂停和重启待继续的任务仍需用户手动继续。
5. 使用官网首页 `ytcfg.set` 中明确登录且唯一的完整 `DATASYNC_ID` 作为试验性连续性信号。保留委托和用户两个部分，不记录其内容。可参考 [yt-dlp 对会话字段的处理](https://github.com/yt-dlp/yt-dlp/blob/master/yt_dlp/extractor/youtube/_base.py)。字段并非稳定公开身份协议，真实账号切换、多频道、隔夜与 Windows 重启尚待验证。未完成这些对照前不要默认开启。

本地日志中 `RecoveryBound` 表示建立了试验绑定，`IdentityUnconfirmed` 表示无法确认，`RecoveryStarted` 与 `RecoveryJoined` 区分发起和合并，`RecoveryVerified` 仅说明新会话通过官网复验，`RecoveryRequestSucceeded` 表示原站解析请求返回。最终成品仍以队列检查为准。恢复失败看 `RecoveryDeferred`、`RecoveryManual`、`RecoveryCancelled` 和 `CleanupPending`。

离线回归使用临时目录和合成身份，包含模拟联网模式。第二条命令使用真实 Edge 和离线专用目录，官网响应同样为合成数据。

```powershell
dotnet run --file tests/YouTubeRecovery.cs -c Release -- --offline
dotnet run --file tests/YouTubeRecovery.cs -c Release -- --browser
```

## 依赖与范围

- App 注册一个 YouTubeAccount，同时提供给设置和本站。复用 LoginStep、IAuthProvider、LoginRequired、Availability 和原有队列等待状态。按站点切换时重新核对目标。关闭账号接入可移除 App 中 YouTubeLogin、YouTubeAccount 和相应授权注册，保留站点与原任务键。
- 官网独立请求只识别明确的登录状态，不跟随跳转。每次授权只绑定固定 HTTPS 主机、请求页面和当前解析范围，签发后 15 秒内组装一次，随私有标准输入送到独立解析进程，发送后清零请求字节。命令行、普通日志、任务与历史不接收会话。解析进程只绑定目标主机，拒绝跨主机传递授权头。提取器还要确认已识别授权，未确认时在获取元数据前停止，不会静默改用访客。媒体连接禁用 Cookie 和自动跳转。
- YouTube 解析和媒体传输可使用系统为本站配置的无认证本机 HTTP 代理，仅接受 localhost 或 127.0.0.1，固定回环端口。代理负责远端解析，应用仍核对目标 HTTPS 域名和路径。无该配置时使用直连检查。其他来源不启用该选项。此路径不能作为任意网站安全出站的证据。

## 验证记录

2026-12-19 桌面复测中，应用重开后成功恢复原有密文，官网复验多次返回三项符合条件的更新，更新后仍可继续授权解析。69 条播放列表全部预检通过并入队，已确认首项开始传输。这项观察只证明该次运行收到了更新，无法反推此前退出原因。隔夜、Windows 重启与长期有效性仍待验证。

从根目录运行 `dotnet run --file tests/YouTubeLogin.cs -c Release -- <参数>`。

| 参数 | 已验证范围 |
| --- | --- |
| --offline | 临时合成密文和固定响应，检查白名单、过期、轮换及删除、重开、并发合并、二次复验、退出迟到与脱敏 |
| --browser | 临时 Edge 离线交接，其他域的模拟数据不可见 |
| --login | 用户本人在专用 Edge 完成登录并关闭，官网复验通过。首次解析受直连网络影响失败 |
| --check | 修复本站代理路径后独立进程恢复，官网复验、公开短片预检、分轨下载、封装及校验通过 |
| --restricted | 仅用户主动执行，在本机遮挡输入框录入获准保存的受限短片。需访客明确被拒且登录后成品通过。此次未完成输入，保留待验 |

YouTube 离线回归 48 项，覆盖取消、换号、身份过期、权限拒绝、队列等待与恢复等。ExternalLogin 2、WebLogin 4、Desktop 104、Protocols 185、InputRouting 50 通过。Release 边界构建零警告零错误。访客公开片在 M1 已出成品，本轮复测遇到站点人机验证，不据此判断内容权限。真实换号、Windows 重启与长期有效性尚未验证。未使用日常浏览器或阶段 0 的数据。
