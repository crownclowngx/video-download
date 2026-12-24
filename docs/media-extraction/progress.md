# 拾流 B–F 实施进度

从 [任务书](ai-implementation-brief.md) 进入，对照 [验收矩阵](plan.md#验收矩阵)。起点为 Windows x64、master、0b4a8e2。任务书为开工时已有的未跟踪文件，保留原文。下表路径相对 src/VideoDownload，未开始项列拟改位置。M1–M7 指里程碑，矩阵的 M1–M4 只指媒体测试。

## 2026-12-19 YouTube 列表和并发下载

当前列表每页最多 99 条，续页另读 1 条作边界检查。打开目录不会启动视频样本解析。69 条公开列表一次实测从请求到目录就绪用时 4.07 秒。用原工作区只读副本核对，4 项已下载、65 项已暂停，0.01 秒识别全部已有记录，无新任务。另查 4 条视频时访客遇到站点人机验证，未验证新列表全部媒体的在线耗时。

离线验证包括同一任务并发两个视频，整组暂停、恢复与自动补位，音视频交错取块、首块延迟、空洞续传、强 ETag 变化和 FFprobe 校验。下文日期较早的分页与连接数是当时的验证基线。

**媒体跳转与续传。** 在线复现 302 的响应体为空。修复后在断点副本上确认跨主机跳转前后的 Range 一致，目标返回准确的 206，新增分块没有覆盖已登记块。桌面重启后补下失败项，首份成品复用了原有 114 块并通过 FFprobe 校验。离线回归还验证越域、版本变化、资源替换、地址夹带范围、无目标、反复跳转和跳转后返回 200 均不发布。

## 实施顺序和隔离审查

1. 先把公开单条从现有选择器送到队列。站点用规范入口重开，文件键只含版本、视频标识、角色。解析器仅返回短期候选。站点校验分轨版本，队列独占发布权。
2. 账号先试用 LoginStep.Message、取消令牌和站点自己的等待逻辑。校园登录样本检验取消和迟到回复。专用配置、授权材料、权限复验都在公共模型之外。实测等待期间继续列表与分片。
3. 列表用 Node.LoadPage 和不可变续页状态，位置和资源分开。HLS、DASH 各自过离线失败矩阵，按实际可用协议接 Vimeo。无权或只有整片时保留原处理方。
4. 访客兜底最后开放。出站隔离需有实际连接证据，先在测试中演练来源隔离和升级恢复。工具回滚独立于账号和任务。站点矩阵只统计有证据的能力。
5. 默认 Core、工作区格式、既有站点、UI 零改动。按阶段运行 git diff 0b4a8e2 -- src/VideoDownload/Core 并检查未跟踪文件，配合独立编译和非本站回归。若出现公共新决策，先记录现有表达缺口、兼容性与独立失败样例，再评审契约。

| 编号 | 状态 | 改动位置 | 通过命令 | 缺少证据与下一步 |
| --- | --- | --- | --- | --- |
| A 复核 | 验收通过 | 无 | 下方基线 | 仅作对照 |
| M1 C1 | 验收通过 | Providers/YouTube/Tracks.cs、YouTubeTransfer.cs | YouTube 离线与公开 | 长时真实中断仍可追加实测 |
| M1 D1 | 验收通过 | Providers/YouTube/YouTubeSite.cs、App.axaml.cs、tests/YouTube.cs | YouTube 离线与公开 | 访客公开片已验证 |
| M2 B1 | 验收通过 | tests/ExternalLogin.cs、YouTubeBrowser.cs | ExternalLogin、WebLogin、YouTubeLogin --login | 专用 Edge 交接和官网验证通过 |
| M2 B2 | 待实测 | YouTubeAccount.cs、YouTubeLogin.cs、SiteGrant.cs | YouTubeLogin --offline、--browser、--check | 独立进程重开通过，Windows 重启、长期有效性待验 |
| M2 D2 | 待实测 | YouTubeSite.cs、tests/YouTube.cs | YouTube、YouTubeLogin --check | 登录公开片成品通过，同一受限授权片对照及真实换号待验 |
| M3 D3 | 验收通过 | Providers/YouTube/Playlist.cs、App.axaml.cs | YouTube 51、YouTubePlaylist --public 与 --signed | 公开列表分页及定位，批量成品用本地夹具。账号私有列表未验 |
| M4 C2 | 离线通过 | Providers/Vimeo/Manifest.cs、VimeoTransfer.cs | Vimeo | 主从、音频组、字节范围、fMP4、TS 本地化。待授权点播 |
| M4 C3 | 离线通过 | 同上 | Vimeo | 静态单周期 DASH，时间线和固定时长序号模板均生成了本地成品 |
| M5 E | 已注册，真实成品待验 | Providers/Vimeo/VimeoSite.cs、VimeoPlayer.cs、VimeoAccount.cs | Vimeo | 官网播放器明文 HLS 已实测到音视频分段，独立提取器保留为实验 |
| M6 F1 | 开发中 | Infrastructure/Network/PublicMediaHandler.cs、worker.py、tests/youtube/metadata_fixture.py | GenericMedia、Vimeo、metadata_fixture.py | 已有单进程请求上限，缺少整棵进程树强制隔离与总预算 |
| M6 F2 | 受阻 | 未注册任何通用来源 | — | F1 未通过，待访客来源隔离和两正例一反例 |
| M6 F3 | 离线通过 | tests/GenericMedia.cs | GenericMedia、InputRouting | 讲义模拟新旧同编号隔离及发布后历史重开，待真实兜底接入后复测 |
| M6 F4 | 离线通过 | tools/ExtractionRelease.cs、Infrastructure/Extraction/ExtractionTools.cs、ExtractionRelease.cs | ExtractionRelease、工具 status | 仅当前锁定包的独立副本。已核对锁定摘要和包声明，跨版本及再分发审核待完成 |
| M7 | 离线通过 | [站点矩阵](site-matrix.md)、tools/VerifyExtraction.ps1 | 默认批量回归 | 登记 4 个已实测站点，其中本轮新增 1 站。扩展批次等待授权材料 |

## 2026-12-18 基线和 M1

- .NET 10.0.303，Release 边界构建零警告零错误。按[任务书](ai-implementation-brief.md)逐条执行 dotnet run --file tests/ 下的 InputRouting、Extraction、Protocols、Regression、Desktop、PhaseC、NetEase 和 YouTubePhase0.cs -- offline。前七项分别 50、21、185、107、104、17、25 个 PASS，实验成品 690392 字节。FFmpeg 和 FFprobe 使用应用工具目录 8.1.2。
- tools/Extraction.ps1 Verify、Extraction.cs -- --probe、python -I -B -S tests/youtube/metadata_fixture.py、Extraction.cs -- --public 通过。Python 3.13.5、Node 24.8.0、yt-dlp 2026.12.12、EJS 0.9.0。公开样本 16 条候选，仅核对独立轨存在。固定响应记录一次元数据请求，未试下媒体。
- dotnet run --file tests/YouTube.cs 用本地合成的 18 秒多块媒体检查错误 200、错位、短读、暂停、换源、过期、损坏和复用。重建工作区和队列后保留手动暂停，手动继续的首个缺块偏移 524288。仅接受带表示、媒体修改版本和长度的独立播放轨，每块记录 SHA-256，存在强 ETag 时一并核对。手动确认前不清理失效断点。合并前分别用 FFprobe 验证本地输入，误标为独立视频的合轨文件也被拒绝。
- dotnet run --file tests/YouTube.cs -- --public 在隔离工作区使用项目指定的公开测试片，经 Avalonia Headless 原窗口、设置临时保存目录、选 1080p、检查 MP4、收藏、预检、队列、FFmpeg、FFprobe、发布、历史重开及收藏重开。成品 565499 字节，测试结束清理。未手动操作系统目录选择对话框，未测试真实长片跨 Windows 重启。
- 工具缺失时按阶段 A 安装锁定包。新入口由 App 的 ISite 和 Specialized 配对注册。停用新粘贴可在组装时传入 acceptNew=false，保留已绑定 ID 的查找。未引入任务迁移或 Core 变化。

## 2026-12-18 M2–M7

上表的测试名按 `dotnet run --file tests/<名称>.cs` 执行。YouTube 的显式在线参数使用真实站点，Vimeo 和 GenericMedia 均用固定响应。

- **身份**　校园账号用现有 LoginStep.Message 表达外部等待，验证取消、迟到、超时、重试及返回设置。WebLogin 的 4 个检查验证原生网页宿主。YouTubeAccount 仅持有站点专用会话能力，访客解析组件没有授权入口。模拟登录后复查目标，身份有效但无权限时拒绝，网络异常不注销，服务端确认过期时释放会话。已在 App 注册账号，详见[正式登录与复验](../youtube/login.md)。受限对照按用户选择保留待验。
- **列表**　每页 50 条，续页重取上一页末条，复制出现次数，节点键用视频与出现次数，文件键不含列表位置。纯列表默认整表，携带视频时先定位指定项。100 项选 1、2、5，预检只查三份详情，第 5 项单改上限，队列仅发布三份。另验第 55 项定位、重复资源、换号替换、第二页授权、取消和边界漂移。阶段 A 偏移分页会重扫早期条目，总工作量随页数近似平方增长，最多 10000 条。不保证重排时能区分相同视频的两次出现。正式组装显式启用 playlists=true，改为 false 可停用列表入口。仅处理 PL、UU，动态推荐和私人短代号不展开。对 [MIT OpenCourseWare](https://www.youtube.com/channel/UCEBb1b_L6zDS3xTUrIALZOw) 的公开上传列表以访客、已登录分别读取 100 条摘要、探测第 101 项并按第 55 项重开。未下载该列表的媒体。补测关闭目录与序号、单项受限保留其他两份供明确确认。
- **分片**　B 站 HlsPlaylist 绑定 BiliApi.Asset 和站内范围类型，网易 PointPlaylist 只处理合轨 TS。两站继续按原策略运行。Vimeo 内部只支持单初始化段、明文完整点播与单周期 SegmentTemplate。生成的本地清单只包含自建文件名。测试用 FFmpeg 生成 320×180、4 秒的四种样本，FFprobe 核对 MP4、H.264、AAC、尺寸和时长。逐协议验证暂停、强 ETag 变化、过期刷新、缺片、清单拒绝及跳转。另验序号模板、清单过期后只刷新一次、同对象范围重叠、独立音频组丢失，以及异常媒体头不能产生断点。无强版本不承诺断点复用。未做跨站抽象。
- **Vimeo**　[官方说明](https://help.vimeo.com/hc/en-us/articles/12427806914577-About-video-file-download-links-from-the-API)描述了账号范围、授权作用域、重定向和地址时效。未使用真实团队或个人账号，未知套餐及视频权限。仅演练公开页和播放器页映射，非公开参数拒绝外发。密码、团队权限、嵌入限制和账号要求采用固定错误分类，均无授权策略，不注册。用户确认暂无授权样本。Vimeo 31、Extraction 26 和 metadata_fixture.py 通过。拒绝完整文件、DRM 或无权时兜底调用为零。
- **出站限制**　C# 的直连媒体路径禁用系统代理、自动重定向和 Cookie，DNS 后核对 IP 并按该 IP 连接。特殊地址排除项参照 IANA 的 [IPv4](https://www.iana.org/assignments/iana-ipv4-special-registry/iana-ipv4-special-registry.xhtml) 和 [IPv6](https://www.iana.org/assignments/iana-ipv6-special-registry/iana-ipv6-special-registry.xhtml) 登记。虚拟 DNS 覆盖 15 个危险地址。Vimeo 手动跳转逐跳重新校验，最多 3 次。每次 Python 解析最多 96 个 urllib 请求、128 次连接、8 次子进程启动，只有显式允许的单条解析可运行脚本。真实 urllib 在模拟 302 后阻断回环目标，第二次 HTTP 处理未发生。限制覆盖当前钩子可见的事件，无法证明其他后端与 Node 子进程全覆盖。通用兜底保持关闭。F3 独立讲义样本先持久化访客任务，再启用同域专属、停用访客新入口，原任务手动继续并发布。
- **安装**　`dotnet run --file tools/ExtractionRelease.cs -- status` 查看实际安装。候选来自项目锁定包，先运行固定响应回归，再用 `activate <候选目录>` 复制到独立目录、核对摘要和许可文件、握手及公开元数据，最后原子切换。用 `rollback` 复验并切回上一安装。在途请求使用原目录。测试在系统临时目录演练损坏包、协议拒绝、取消、损坏回退目标、切换和回滚，模拟账号及任务文件保持不变。候选除摘要外还核对 METADATA 包名、版本、仓库地址、许可证表达式及许可文件。本机正式目录只执行 status 与 Verify，未切换或删除。当前锁不接受任意新版本。

## 2026-12-18 收尾验证

- M7 的 `pwsh -NoProfile -File tools/VerifyExtraction.ps1` 默认 20 组全部通过，跳过 0 组。包含 Release 边界构建、工具摘要、固定响应、原站点、桌面、登录和媒体回归。联网结果单列。
- 加入提取器身份检查（57a14e0）后，再次运行 YouTubeLogin --check 和 YouTubePlaylist --signed，公开短片成品及真实列表跨页重开通过。此前 YouTubePlaylist --public 也已通过。最后复跑 Extraction --public 时工具握手正常，YouTube 单片访客请求触发人机验证，未出候选。保留 M1 历史成功记录，本轮访客单片未重验通过。
- 下一项可独立补充 F1 的进程树强制网络边界与嵌入限制。在受限样本、真实换号、长期重启以及 Vimeo、MOOC 授权样本可用后，按对应站点记录分项复测。未注册通用入口、Vimeo 和 MOOC。

## 2026-12-18 公开链接小流量实测

使用项目锁定的 yt-dlp 2026.12.12 和 EJS 0.9.0。未下载完整视频，未入队，临时测试目录已清理。

| 入口与命令 | 结果 | 验证边界 |
| --- | --- | --- |
| [MIT OpenCourseWare 上传列表](https://www.youtube.com/playlist?list=UUEBb1b_L6zDS3xTUrIALZOw) · `dotnet run --file tests/YouTubePlaylist.cs -c Release -- --sample` | 已登录，跨页探测到第 101 项，重开第 55 项仅选中目标。H.264 与 AAC 分轨预检通过，C# 核对 206 和范围后读取视频轨 16384 字节并取消 | 列表内容会变化。未继续读取音轨或封装。授权仅用于本次 YouTube 请求 |
| [Big Buck Bunny](https://vimeo.com/1084537)、[Sintel re-rendered](https://vimeo.com/19934655)、[Elephants Dream](https://vimeo.com/1132937) · `dotnet run --file tests/VimeoPublic.cs -c Release -- --sample` | 3 个访客请求在解析阶段停止。锁定提取器的 Web 客户端提示需要登录，未获得可提交轨道 | 仅测试中让元数据请求使用已配置的本机代理。未借用 YouTube 身份，未开放桌面入口。此结果不能推断影片本身私有 |
| [Mux HLS](https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8)、[Akamai DASH](https://dash.akamaized.net/akamai/bbb_30fps/bbb_30fps.mpd) | 独立网络对照，读取公开清单，对首个 TS 片段和 DASH 首个音视频片段分别请求 0–1023 字节，均返回 206，核对 TS 同步字节及 styp 头 | 仅固定公开测试流的直接连接，未经过网页提取器或应用队列，不计为新增站点 |

## 2026-12-24 Vimeo 课程实测

在 Windows 上从 SLMath 2021–2026 清单读取到 2,844 条可离线绑定的播放器链接。哥伦比亚大学渗流与格点模型暑期课程的 16 讲各自核对了播放器、音视频清单和时长，16 讲均通过预检。第一讲 [Columbia June 8 - Lecture A](https://player.vimeo.com/video/1200244983) 同时验证了直链和清单的文件引用。官网 viewer 确认持久会话有效。仅凭普通 HTTP 请求仍遇到连接验证，使用隔离浏览器加载原播放器后取得清单。

第一讲在独立队列中实际读取视频和音频分片，合成前停止并清理。真实发布数为 0。该公开样本不能证明仅登录可见的内容或长期会话可用。运行 `dotnet run --file tests/Vimeo.cs -c Release` 验证离线清单、权限、分段重试、恢复及队列发布。下方 12 月 18 日记录为接入前的对照。

## 2026-12-18 Vimeo 官网登录

在 App 仅注册 VimeoAccount 授权方。初版内嵌页面拦截了 Google 登录弹窗。已改为与 YouTube 共用独立 Edge 窗口的启动和清理逻辑。Vimeo 登录使用独立临时目录，只交接 Vimeo 域允许的会话。官网身份复验只向本站 viewer 接口发起请求，不跟随重定向。持久会话以 Windows 当前用户 DPAPI 保护，保存在拾流数据目录的 vimeo.session，非持久状态仅保留在内存。退出时清除本机记录。

已从拾流设置打开 Vimeo 专用 Edge 窗口。回归覆盖外部等待、取消与第三方同名会话隔离。真实身份复验及带身份的媒体访问待确认，VimeoSite 暂未注册。打开登录窗口不能证明有权保存视频。

## 隔离复核

最终 Release 边界构建零警告零错误。相对 0b4a8e2 的 Core、UI、B 站、网易各站目录均无差异。没有新增 Core 文件。批量验证包括 YouTube 51、ExternalLogin 2、Vimeo 31、GenericMedia 10、ExtractionRelease 6、Extraction 26、WebLogin 4、元数据 4 及本机登录离线验证。原站点与通用回归同上。Git 检查没有新增媒体、工具二进制、真实身份或解析响应。首批 f9a8ebf，登录 8f5e6db，列表 6b5cc31，点播与权限分类 a321f48，出站与回滚 0dd9812。均为本地提交。

从仓库根目录运行以下命令。前两项应无输出。最后一项独立编译 Core、基础设施和桌面，另用 Protocols、InputRouting 与校园、讲义样本核对语义。

```powershell
git diff 0b4a8e2 -- src/VideoDownload/Core
git ls-files --others --exclude-standard -- src/VideoDownload/Core
dotnet build -c Release -p:CheckBoundaries=true
```
