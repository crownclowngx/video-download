# BIMSA 活动、单视频与课件下载

桌面已注册 [BimsaSite](../../src/VideoDownload/Providers/Bimsa/BimsaSite.cs)。支持官网活动页、单视频与课件。多条地址可分行粘贴。访客访问，不需要登录、浏览器或本地课程清单。

## 课程说明文件

在资源库下载 BIMSA 课程清单时，默认把 UTF-8 的 `综合.md` 放在每门课程的根目录。按年份批量下载每门一份，从录像、讲义分组或单个资源进入同样附带所在课程的说明。选择「综合」可以只保存 Markdown。文档可预览，也可取消勾选。开启「跳过已下载」后，已发布且本地未变化的同版说明可复用。

文档保留清单中的课程中英文标题、原地址、版本、课程编号、标签、讲师、时间、课程要点、简介、先修要求、大纲、参考资料和讲师介绍。各项按清单实际内容输出，文末按原顺序列出整门课的录像、课件和参考网页链接。即使只选一讲，索引也保留整门课。参考网页不作为文件下载。清单变化后需重新选择，避免新版介绍与旧任务混用。

直接粘贴播放页时，如果官网明确给出活动目录且活动清单中包含当前视频，则附上该活动的综合资料。无法确认所属活动的播放页以及单独粘贴的 PDF、PPTX 地址仍可独立下载，不通过课件编号猜测课程。

## 活动页使用方法

从 [活动索引](https://bimsa.net/web/activities.html) 复制一个活动标题的地址，例如 [Moduli spaces of vector bundles: curve case](https://bimsa.net/activity/Modspaofvecbuncurcas/)。索引中的公开标记只能用于初筛，实际条目取决于活动页内容。软件不爬取整个索引。

默认选中全部可用文件。可以单独选择综合、视频、课件，展开分组逐项选择，或关闭目录选项。默认保存结构如下。

```text
Moduli spaces of vector bundles_ curve case/
├── 综合.md
├── 视频/
│   └── 10-13 88807.mp4
└── 课件/
    └── 10-13 88807.pdf
```

- [活动解析](../../src/VideoDownload/Providers/Bimsa/BimsaActivity.cs) 直接读取 HTML 内嵌的 JSON 值，不执行 JavaScript。先核对活动目录、编号和标题。未知模板或清单结构缺失时停止解析。
- **课程** 的 `detailJSON` 为对象。独立读取 Vue 数据中的 `videos`、`notes`，保留原始次序。空 ID 加日期只展示排期，保留在综合资料中，选择器中禁用。已声明链接但网络请求失败的文件由预检单独报告。
- **研讨班、讲座** 的 `detailJSON` 为数组，`talkJSON` 为报告列表。**会议、工作坊、学校** 常用 `details`、`talks`。按时间整理报告，分别核对视频和课件。会议模板要求逐场明确公开，研讨班未声明单场标记时按活动公开标记处理。只识别已支持的官方文件名。同一文件在当前活动中重复引用时只下载一次。
- [综合资料](../../src/VideoDownload/Providers/Bimsa/BimsaMarkdown.cs) 可在选择页预览。收录课程基本信息、讲师、时间地点、先修要求、简介、大纲、参考资料、报告日程、官网资源链接和无文件的排期。跳过网页控件、会议密码、隐藏字段和脚本。以活动目录、编号、正文摘要重建综合资料。预检或执行时发现内容改变会要求重新解析，避免静默混合两个版本。
- 文件键与单条入口一致。课件不依赖视频能否播放，不按日期或数组下标推断文件名。只有排期时仍可保存综合资料。站点清单交换、Git 启动同步和登录均未接入。

### 联网抽查

| 活动目录 | 视频 | 课件 | 实际情况 |
| --- | ---: | ---: | --- |
| Modspaofvecbuncurcas | 20 | 20 | 另有 4 个视频排期。综合资料经队列发布。完整预检通过 20 个视频、18 份 PDF，88821.pdf 和 88823.pdf 返回 404 |
| AI-MatRes | 11 | 11 | 另有 1 个视频排期，全部文件预检通过，综合资料已发布 |
| DeeLea | 24 | 24 | 课件全部为 PPTX |
| AMinonRes | 4 | 4 | 研讨班逐场解析，全部预检通过 |
| AdvHomTheVIII | 7 | 0 | 逐场核对后剔除未明确公开的链接 |
| Colloquium | 19 | 15 | 同一活动兼有 PDF 和 PPTX |
| MulAnaforStoDyn | 0 | 6 | 仅有讲义 |
| QuaInfMatPri | 0 | 0 | 保留 16 个排期，只有综合资料可下载 |

活动测试默认检查目录与综合资料，`--all` 额外预检全部文件，`--download` 对活动只实际下载综合 Markdown。未对整课进行批量下载。

```powershell
dotnet run --file tests/BimsaPublic.cs -c Release -- 'https://bimsa.net/activity/AI-MatRes/' --all --download
```

## 单文件入口

| 输入 | 规范入口 | 稳定文件键 |
| --- | --- | --- |
| [单讲播放页](https://bimsa.net/bimsavideo.html?id=52716.mp4)或同编号的 `/class/postVideo.php?id=52716.mp4` | `https://bimsa.net/bimsavideo.html?id=52716.mp4` | `v1:video:52716` |
| [带随机参数的 PDF](https://bimsa.net/doc/notes/52716.pdf?id=0.8247698998705896) | `https://bimsa.net/doc/notes/52716.pdf` | `v1:note:52716.pdf` |
| [PPTX](https://bimsa.net/doc/notes/29250.pptx) | `https://bimsa.net/doc/notes/29250.pptx` | `v1:note:29250.pptx` |

**视频。** 本站特例仅允许播放器明确声明的公开合轨 MP4。官网个别视频标识或播放页字段使用大写后缀（如 `48309.MP4`），按大小写不敏感识别并规范化为小写，直链与小写后缀等价。与[多站点解析设计](../media-extraction/design.md)中的通用提取器隔离。解析、预检和执行分别核对官网播放页的播放路径、当前讲次和唯一的文件标识。标题含日期，原画质保存，不转码。没有匹配项、受限或播放方式改变时停止，不查找原文件、备份或其他平台。

**课件。** 只接受 `/doc/notes/{数字}.pdf` 和 `/doc/notes/{数字}.pptx`，去掉网页附带的随机 `?id=...`。单独以编号命名，保留原后缀。无须访问播放页或准备媒体工具。

**传输。** [BimsaClient](../../src/VideoDownload/Providers/Bimsa/BimsaClient.cs) 使用固定官网 HTTPS 路径，不跟随跳转。预检用前 12 字节核对文件头、类型、响应区间和总长度。执行时单连接完整 GET，经共享预算写入暂存，长度须匹配本次响应。同一任务中的多个独立文件按“每个任务并发文件数”的设置在共享预算内并发，分块设置不影响同主机上限，各自使用独立暂存与发布记录。视频由 MediaTools 检查 MP4 容器、分辨率和一条视频加一条音频，官网未提供可信预期时长。PDF 检查文件头尾，PPTX 检查 ZIP 目录和必要文档项。校验成功后由队列发布。两类文件中断后均需确认从头下载，不拼接旧数据。

## 1. 实测与复现

- `52716` 播放页与接口可定位 2025-06-20 的 Geometric approach to random matrices and asymptotic representation theory。访客预检 281,622,554 字节。PDF 带与不带随机参数的区间响应 ETag、总长和头部相同，带参数入口完整下载并发布 1,345,996 字节。
- `88850.mp4` 经真实队列完整下载 282,253,780 字节，FFprobe 校验和队列发布通过。`29250.pptx` 经真实队列下载、校验和发布 286,216 字节。
- [离线回归](../../tests/Bimsa.cs) 覆盖分享文案、入口规范化、独立课件、错误讲次、权限拒绝、类型不符、传输中断、重下确认和本地媒体校验。需要本地 FFmpeg 与 FFprobe，可通过 `SHILIU_FFMPEG_DIR` 指定。
- [访客回归](../../tests/BimsaPublic.cs) 默认仅做预检。加 `--download` 使用临时工作区跑完整队列，退出时清理样例。

```powershell
dotnet run --file tests/Bimsa.cs -c Release
dotnet run --file tests/BimsaPublic.cs -c Release -- 'https://bimsa.net/bimsavideo.html?id=52716.mp4'
dotnet run --file tests/BimsaPublic.cs -c Release -- --download 'https://bimsa.net/doc/notes/52716.pdf?id=0.8247698998705896'
dotnet run --file tests/BimsaPublic.cs -c Release -- --download 'https://bimsa.net/bimsavideo.html?id=88850.mp4'
```

## 2. 官网样例与调研记录

从 [BIMSA Activities](https://bimsa.net/web/activities.html) 进入 [AI-Assisted Mathematical Research](https://bimsa.net/activity/AI-MatRes/)，活动 ID 为 `1884`。选取 2026-09-29 的 [Ce Shen 讲次](https://bimsa.net/bimsavideo.html?id=88850.mp4)，讲次 ID 为 `88850`。以下请求均未携带账号、Cookie 或 Referer。

| 资源 | 实际请求 | 实测结果 |
| --- | --- | --- |
| 讲次视频 | `GET /class/postVideo.php?id=88850.mp4` | 普通请求返回 200。请求开头和非零偏移字节均返回 206，Content-Range 总长 282,253,780 字节。类型为 `video/*`，未见 ETag 或 Last-Modified |
| [讲次 PDF](https://bimsa.net/doc/notes/88850.pdf) | `GET /doc/notes/88850.pdf` | 全量读取 3,504,642 字节，文件头为 `%PDF-1.7`，尾部有 `%%EOF`。有强 ETag 和 Last-Modified |
| [Deep Learning](https://bimsa.net/activity/DeeLea/) 的 [PPTX](https://bimsa.net/doc/notes/29250.pptx) | `GET /doc/notes/29250.pptx` | 全量读取 286,216 字节，ZIP 校验通过，含演示文稿主文件和 10 张幻灯片。[对应播放器](https://bimsa.net/bimsavideo.html?id=29250.mp4) 使用相同视频接口，开头请求返回 206 |

初次调研时仅读取 MP4 头部和部分区间，用本地 ffprobe 读取 moov 元数据，确认同一文件含 H.264 视频（3840×2160）和 AAC 双声道音频，时长约 1 小时 51 分 18 秒。播放器未提供 HLS、DASH 或独立轨道。未做完整解码或跨日有效性验证。播放器声明仅供学术学习交流，禁止在其他平台转载或商用，且隐藏下载按钮。访客可读取只说明技术可达，使用需遵守站方要求。

## 3. 活动和讲次的关系

1. 活动页加载 [activities.json](https://bimsa.net/json/activities.json)。外层对象的 `data` 是 JSON 字符串，需再次解析。以活动 ID 定位，按当前 `Folder` 进入 `/activity/{Folder}/`。列表的公开字段可能是字符串，显式判断值为 1。公开标记只能筛选候选，仍须检查文件是否存在。
2. 课程页从内嵌数据读取 `detailJSON`、`videos`、`notes`。只解析数据，不执行网页脚本。主样例的 12 个视频位置中有 1 个 ID 为空，实际有 11 个视频和 11 份讲义。空 ID 跳过，不拼地址。研讨班如 [A Minicourse on Resurgence Theory](https://bimsa.net/activity/AMinonRes/) 使用 `talkJSON`，可复用下游取址规则。
3. 视频使用官网给出的完整文件标识进入 `/bimsavideo.html?id={Video}`。当前播放器的 `cid` 和 `list` 可核对讲次 ID、完整日期、标题、Video、Notes 及公开状态。按 ID 关联，不依赖日期、数组下标或标题。课程页上的独立附件要单独保留，不能要求先有视频。
4. 当前播放器将 `Video` 作为查询参数交给 `/class/postVideo.php`，使用 GET。播放计数请求不参与取址。只识别已验证的播放器规则，不猜扩展名，不尝试替代原文件路径。
5. 公开课件使用页面明确给出的 `Notes` 或附件 ID 及原后缀，按路径段编码后请求 `/doc/notes/{Notes}`。样例无需页面附加的随机查询参数。不得从视频文件名推导课件。非公开、特殊授权及无法判断公开性的分支不套用此规则。

## 4. 后续课程清单调研（待讨论）

建议固化活动 ID、讲次 ID、资源类型和官网给出的文件标识，保留活动页或播放页作为复查入口。独立课件缺少讲次关联时用活动 ID 和附件标识定位。标题和日期只作辅助核对。实际传输 URL 由 BIMSA 适配器在预检和执行时重新生成，不把临时地址、凭据和解析原文写入任务、历史或日志。

| 观察到的变化 | 处理 |
| --- | --- |
| 课程目录改名、文件入口路径变化 | 先按活动 ID 重找 Folder，再核对讲次、资源类型和文件标识。已支持的地址规则可自动更新，未知模板明确报解析规则变化 |
| 地址不变，服务端替换了内容 | 版本校验失败则丢弃旧断点。标识改变、同讲次出现多个无法区分的候选或后缀改变时，停止并要求重新确认 |
| 播放器改成 HLS、DASH、第三方嵌入或其他协议 | 根据页面声明和真实响应重新识别。仅使用已实现且通过验证的策略，不沿用 MP4 断点，不自动改绑处理方 |
| 404、410 或返回 HTML | 重新解析原入口一次，仍缺失则报告失效。登录页、401、403 或明确受限直接报告访问条件，不换源。429 和暂时性网络错误按有限退避重试 |

课件后续可考虑用强 ETag 搭配 Range、If-Range。样例 PDF 在 ETag 匹配时返回 206 且与完整文件对应区间一致，故意传入不匹配值时返回 200。只有 206 的起止偏移、总长和版本都吻合时才可以追加。当前未实现续传。
