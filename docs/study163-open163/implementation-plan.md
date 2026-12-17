# 网易云课堂与网易公开课下载实施计划

2026-12-17 · 待开发 · 依据 [工程开发模式](../development.md)、[资源树约定](../resource-tree.md) 和 LEL 本地文档 `D:/code/lel-decode/docs/platforms/study163-open163/README.md` §2–6、§8、§10。下文样本均来自同一工作区的 `artifacts/public_probe/`。本次核对了已保存的响应和实验记录，尚未在拾流中联网下载。

**本期先接[双站官方网页登录](login-plan.md)，再完成 N0–N3。** 登录从设置单独验收，免费课继续允许访客访问。下载先用公开课的 JSON 接口串起分集定位、预检、保存和历史重开，再将文件传输用于云课堂，集中验证 DWR 目录和逐课时取址。N4 课件与 N5 已购内容后置。[中国大学 MOOC](../icourse163/implementation-plan.md) 另行实施，可复用网页登录交互。

## 1. 首次交付怎么验

粘贴 [公开课单集](https://open.163.com/newview/movie/free?pid=EHE4FVNHS&mid=YHE4FVNII) 和 [云课堂课程](https://study.163.com/course/introduction/1003050007.htm)。第一条定位到《冰心"爱的哲学"评析（上）》，默认只勾该集，仍能切到整课。第二条展示章节和 4 个课时，手动只选 `1003469025`。同批提交两份 MP4，暂停一份，另一份可完成。重启后继续，核对成品、历史与资源库重开。失效的单集链接不得改选整课。

| 阶段 | 实施内容 | 进入下一阶段的依据 |
| --- | --- | --- |
| 登录先行 | 在现有账号弹层加载官网，分别接入云课堂与公开课的身份验证、保存和退出。 | 两站分别完成官网授权、应用侧复验、重启复验和独立退出。无需已购账号。 |
| N0 固定样本 | 从下表提取最小脱敏样本，搭本地 HTTP 测试。确认两站各一份允许保存的 MP4、实际音视频轨道与可用的版本校验信息。 | 能区分目录可见、资源可保存、传输成功和成品校验通过。记录版本依据，无法判断时按重下处理。 |
| N1 公开课免费版 | 桌面和移动链接、按集定位、MP4 直链、单文件暂停恢复、队列发布、历史重开。 | 24 个唯一分集，指定集只提交一个视频。重复链接、无效 pid、缺失 mid、过期地址和重名冲突有回归。 |
| N2 云课堂普通课 | 接 DWR 目录、课时签名和 VOD 选档，复用 N1 传输。完成上面的双站场景。 | 4 节课可选，单选只请求对应课时的签名。受限课时不阻塞其他文件。混合 B 站时画质与历史互不影响。 |
| N3 两站明文 HLS | 支持已结束、音视频合一的 TS 点播列表，补齐分片恢复、封装和校验。 | 两站各一份完整样本，实测断网、重启、地址更新和清单变更。公开课同档优先 MP4，用仅保留 HLS 候选的测试覆盖回退。 |
| N4 独立文件 | 公开课 SRT、云课堂原始 PDF。另取真实音频和附件样本，确认目录类型、稳定标识、授权和后缀后逐项接入。 | 仅选 PDF 时视频签名与 VOD 请求为零，仅选字幕时无视频传输。补下时已提交的视频不会重复入队。缺样本的类型单列待验。 |
| N5 已购内容 | 复用已接入的登录，分开验证已购与未购响应。先做已知课程链接，再评估订单分页和“我的课程”。 | 每站用有权保存的真实账号完成一份成品，并验证换号、过期、未购买和取消。按站点分别开放。 |

N1–N2 可先发布 MP4 能力。只有 HLS 的文件在 N3 前提示具体原因。首版只处理用户有权保存的内容。加密、二次包装、DRM、直播、云课堂旧子域、微专业、有道和自动加入课程均不列入首版。LEL §4 的受保护样本单独登记，不作为明文下载通过的依据。

## 2. 代码放在哪里

沿用一个 C# 工程，在 [App.axaml.cs](../../src/VideoDownload/App.axaml.cs) 先注册两个 `IAuthProvider`，N1、N2 再分别注册 `ISite`。登录阶段评审通用网页步骤和账号弹层。**其后的 N0–N3 预计无需再改 Core 或工作区格式。** 继续使用 [InputResolver](../../src/VideoDownload/Core/InputResolver.cs)、选择器、预检、队列、历史、暂存清理和共享限速。新增站点无需独立的批量历史文件或下载引擎选项。

| 建议位置 | 职责和约束 |
| --- | --- |
| `Providers/Open163/` | `OpenSite` 负责入口和文件恢复，免费接口客户端负责课程与字幕，VIP 客户端后置。免费请求不带登录凭据。 |
| `Providers/Study163/` | `StudySite`、DWR 客户端与有限语法解析器、课时及 VOD 客户端、课件解析。VOD 目前只有云课堂需要，先留在这里。 |
| `Providers/NetEase/` | 两站共用直链传输、明文点播和私有断点代码。调用方提供已选来源、地址刷新及校验规则。按站点隔离会话、Referer、允许访问的域和缓存。共享代码不注册为第三个站点。 |
| `Infrastructure/Media/` | 复用 [MediaTools](../../src/VideoDownload/Infrastructure/Media/MediaTools.cs)。N3 单独评估迁移 [HlsPlaylist](../../src/VideoDownload/Providers/Bilibili/HlsPlaylist.cs) 的纯解析部分，解开 `BiliApi.Asset` 和 `MediaByteRange` 依赖。由各站校验解析后的地址，保留 B 站原校验和下载策略，先跑原有 HLS 用例。 |

## 3. 两条解析路径

### 网易公开课 open163

1. 接受 `open.163.com/newview/movie/free?pid=…` 及 `c.open.163.com/mob/video.htm`、`m.open.163.com/mobile/free/gb/video` 的 `plid`。规范化为桌面地址，保留明确的 `mid`。分享文案只提取支持的链接。首版不抢占裸编号，嵌套跳转链接待验证后接入。
2. 首选 `GET https://c.open.163.com/open/mob/movie/list.do?plid={pid}`。校验业务码、课程归属与 `videoList`，按接口顺序展示，按 `mid` 核对重复和冲突。短期按课程合并并发查询，执行时按需刷新，避免整课每集重复拉目录。
3. 取实际非空的 `mp4*Url`、`m3u8*Url` 和 `subList`。页面仅在接口故障且能按同一分集标识绑定媒体时回退。禁止把标题数组和 URL 数组直接按下标拼接。明确无效、拒绝访问或映射不确定时保留错误。
4. 字幕按语言及稳定轨道标识独立保存，首版只接有效 SRT。若同语言多轨无法唯一定位，要求重新核对。VTT 后续单独确认输出规则。

### 网易云课堂 study163

1. 接受 `study.163.com/course/introduction/{cid}.htm` 和 `/course/…?courseId={cid}`。同课同目标规范化为一个入口。带明确课时目标的链接须先核验参数和归属，无法识别或定位时提示重选。
2. 用文本 POST 调 `PlanNewBean.getPlanCourseDetail.dwr`。从回调的 `courseDto` 沿 `chapterDtos → lessonDtos` 数组引用还原原序，按对象读取字段，核对 `courseId` 与 `chapterId`。只解析需要的赋值、引用、数组和转义，不执行脚本。测试字段重排、引号、分号、重复标题、悬空引用和异常回调。
3. 视频 `type=2`，PDF `type=3`。未知类型保留说明。目录阶段不逐课时取址。按选择器样本和预检需要调用 `LessonLearnBean.getVideoLearnInfo.dwr(lid,cid)`，再将 `videoId`、`signature`、`clientType=3` 以表单提交到 `vod.study.163.com/eds/api/v1/vod/video`。读取 `result.videos`。权限、试看范围和媒体可用性逐项核对，不能把试看当完整课时。
4. PDF 独立走 `getTextLearnInfo`，校验响应和 PDF 内容。音频取址见 `getAudioLearnInfo`，附件见 `getLessonReferenceVoByLessonId`。`hasReferences` 只用于提示可能有附件，使用 `OptionalTypes` 在关闭类型时跳过加载。附件查询失败保留独立重试。

## 4. 选择、输出和失败恢复

- **范围。** 公开课为课程 → 集，云课堂为课程 → 章 → 课时。视频可挂在节点自身，字幕和附件为子文件。课时内共享带课程标识的 `CountId`，单位分别为集、课时。整课入口默认整课，明确目标默认当前集或课时。视频和正文 PDF 默认开启，字幕与附件默认关闭。用 `Catalog.Focus / Initial / Scopes / Folders` 描述定位、当前章、整课与目录开关。动态首页和续页都经 `LoadPage` 发布，预先展开定位快捷目标。
- **身份。** `Node.Id` 按完整出现路径生成。`ResourceRef.Site` 为实际处理站点，建议 `Key` 采用版本化的 `v1/free/{pid}/{mid}/video`、`v1/course/{cid}/{lid}/pdf` 等结构，字幕与附件追加稳定子项 ID。原资源替换或缺失时要求核对。标题、列表下标、临时 URL、签名和账号凭据均不作身份。
- **输出。** 视频用 `MediaMode.VideoAndAudio`，固定 MP4。两站各有视频配置组，`QualityLimit=0` 为最佳，正值为组内上限。云课堂用 1/2/3，公开课按实际 SD/HD/SHD 映射，仅展示有效档位。上限内取最高可用，同档 MP4 优先于明文 HLS。没有合规档位时提示调整，禁止套用 LEL 缺档取全局最高的规则。FLV 等有真实样本后再评估无损封装。
- **批量与历史。** 画质上限仅在同组批量设置和记忆，单项覆盖不写偏好。固定 PDF、SRT 各有独立 `TypeId`。沿用 [判重和恢复规则](../protocol-evolution.md)，按稳定引用、有效规格、`OptionScope` 和规范路径判重。跨组或组内选项缺作用域须确认，固定文件核对原后缀。历史按规范入口重开，磁盘同名走现有冲突流程。
- **传输。** `Inspect` 只核对权限、候选、后缀及成品和额外暂存估算。执行按稳定引用重新取址，过期时最多主动刷新一次，复核原规格。共用 `ITransferBudget`，按响应流占用主机配额并按实际字节计费。直链核对强版本依据、实际总长、206 区间与本地片段。Range 返回 200 时禁止追加。无法证明可续传时用 `RestartRequired` 请求确认。
- **点播。** 核对 `#EXTM3U`、结束标记、分片及相对地址，拒绝受保护或不支持的列表。按原序下载，核对清单版本、序号、时长、来源版本与本地摘要后才复用完成段。清单变化且无法确认一致时要求重下。策略指定轨道映射，按需封装。两种视频路径都检查容器、音视频轨道与时长，校验通过仅交付暂存成品，由队列发布。
- **登录与权益。** 按[网页登录方案](login-plan.md)先验证身份。建议登录可以跳过，只有已确认需要身份的操作进入待登录。换号从首页重建身份相关目录，恢复明确选择后复查权限。免费公开课不依赖 VIP 身份。N5 再用 `getCourseInfo.do` 复查公开课权益和媒体，订单列表用 `myOrders.do`。

## 5. 样本和回归

| LEL 留存样本 | 已有证据 | 拾流应补的验证 |
| --- | --- | --- |
| `open163_live_mob_list.json` 与 `experiment_4videos_2026-12-17.json` | `EHE4FVNHS` 有 24 个唯一 mid，页面有 48 条 MP4。首集 `mp4SdSize` 为 16,250,880 字节，Range 总长为 16,251,040 字节。 | 目录大小仅作估算。用响应校验总长，覆盖相差 160 字节的续传。首集另有 30 段 HLS，核对两种成品的时长。 |
| `study163_plan_course_detail.dwr.txt` | `1209403892` 有 11 章、142 个唯一视频课时。87 条标记有附件，13 个关联对象标记可学习、129 个标记不可学习。 | 依引用还原 142 个课时。分别统计可见、可学习、可保存和已完成数量，附件标记不视为已取得文件。 |
| `experiment_free_study163_2026-12-17.json` | `1003050007 / 1003469025` 有三档 MP4。`1004987028 / 1284267257` 为 82 节课程中的 30 段明文 HLS 样本。 | 限档、缺档、未知大小、首中末课时、断点失效和完整封装。首段成功不能代表整课成功。 |
| LEL §3、§6 与附录 A | `M6GOB7TT6` 有字幕线索。两个登录样本均缺已购内容验证。 | 补真实字幕、PDF、音频、附件和自有已购样本。分别记录模拟响应、真实接口和实际成品。 |

计划新增 `tests/NetEase.cs` 和脱敏样本目录 `tests/fixtures/netease/`。本地 HTTP 断言请求次数、错误隔离、取消和恢复。按[回归入口](../protocol-evolution.md#5-任务持久化与回归)执行以下命令，媒体工具用例跳过时单独记录。

```powershell
dotnet build -c Release -p:CheckBoundaries=true
dotnet run --file tests/NetEase.cs
dotnet run --file tests/Protocols.cs
dotnet run --file tests/Regression.cs
dotnet run --file tests/Desktop.cs
dotnet run --file tests/PhaseC.cs
```

桌面按[验收用例](../../design/acceptance.md)核对深浅色、常规和紧凑窗口，覆盖 URL、资源库、范围切换、先提交可用文件、队列、历史重开及登录恢复。每期交付注明已测课程、已校验成品数、失败原因与未测范围。
