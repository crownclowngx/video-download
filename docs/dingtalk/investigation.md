# 钉钉视频接入调研

2026-12-24 · 调研时已核对 GitHub 源码和钉钉直播登录页，未用真实账号授权、解析私有内容或下载成品。开发范围与排期见 [P0 / P1 实施方案](implementation-plan.md)。后续桌面试验入口和离线结果见[验收记录](verification.md)。

**建议先验证一场群直播回放。** 用户粘贴分享链接，在独立 Edge 窗口用钉钉扫码，回到拾流确认场次和保存权限，选择输出位置并生成 MP4。其余入口共用账号交互，分别验证身份适用范围、资源归属和下载权限。

## 扫码能解决什么

本次从[钉钉直播分享页](https://h5.dingtalk.com/group-live-share/index.htm?type=2#/)点击登录后，统一身份认证页默认选中“扫码登录”。切到“账号登录”会出现手机号输入框。拾流首版只需提供一个“去钉钉扫码”入口。二维码、验证和授权确认都由官网处理，拾流不收集手机号、密码或短信验证码。

需要独立验证两种身份的适用范围。

- **网页版会话。** 扫码后向官网复验用户和目标组织，再检查具体回放能否保存。直播、闪记和钉盘分别验证，不将一个域的登录结果推及其他域。只有观看权限或无法确认保存权限时，不提交该项。
- **开放平台凭证。** [阿里云钉钉 C# SDK](https://github.com/aliyun/dingtalk-sdk/blob/d0641dcd827f630c6f86dc295349f51be1338168/dingtalk/csharp/core/live_1_0/Client.cs#L1991-L2048) 提供 `GetLiveReplayUrl`，传入 `liveId`、`unionId`，支持钉钉访问令牌。[响应模型](https://github.com/aliyun/dingtalk-sdk/blob/d0641dcd827f630c6f86dc295349f51be1338168/dingtalk/csharp/core/live_1_0/Models/GetLiveReplayUrlResponseBody.cs) 以 HLS 清单为例。[直播信息查询文档](https://open.dingtalk.com/document/development/queries-the-live-streaming-information)列有应用类型和读权限，仅适用于该查询。回放下载接口的可申请范围、所需凭证及分享链接到 `liveId` 的对应关系仍待验证。不能假定个人扫码会话可以直接调用该接口。

## 五类入口分别验证

| 入口 | 代码或样本依据 | 首先要核对的条件 |
| --- | --- | --- |
| 群直播、培训回放 | [GoDingtalk](https://github.com/NAXG/GoDingtalk) 识别 `n.dingtalk.com/dingding/live-room/index.html` 的 `roomId` 和 `liveUuid` | 对照同一场的发起人和观看者，查明官网如何表达下载权限。只接已结束、有明确授权且来源可验证的点播 |
| 在线课堂 | [itsHenry35 的课堂脚本](https://github.com/itsHenry35/dingtalk_video_downloader) 从钉盘打开课堂录像。官方[专递课堂模型](https://github.com/aliyun/dingtalk-sdk/blob/d0641dcd827f630c6f86dc295349f51be1338168/dingtalk/csharp/core/edu_1_0/Models/GetRemoteClassCourseResponseBody.cs#L90-L120)另有多条录制记录 | 旧脚本只能说明一种历史入口。核对当前分享页实际指向课堂记录、直播回放还是钉盘文件，逐段保留场次和录制标识 |
| 会议云录制、闪记 | 官方[云录制列表和播放信息](https://github.com/aliyun/dingtalk-sdk/blob/d0641dcd827f630c6f86dc295349f51be1338168/dingtalk/csharp/core/conference_1_0/Client.cs#L3802-L4111)与[闪记音频](https://github.com/aliyun/dingtalk-sdk/blob/d0641dcd827f630c6f86dc295349f51be1338168/dingtalk/csharp/core/conference_1_0/Client.cs#L4866-L4920)分开查询 | 一场会议可有多个录像。分别核对录像、媒体标识与权限。闪记只有音频或转写时提示无视频，不生成空 MP4 |
| 群文件、钉盘视频 | [旧版下载接口](https://open.dingtalk.com/document/development/obtain-download-file-info)已停止新增接入，[新版存储下载接口](https://open.dingtalk.com/document/development/obtains-the-download-information-about-a-file)面向企业内部应用 | 复查空间、目录项、版本和下载权。按现有工程约定，仅有原文件下载地址时停止，另查是否存在可验证的授权播放流 |
| 已购课程 | [学无止](https://github.com/Xue-Wu-Zhi/xuewuzhi-downloader#readme)明示公开仓库不含平台适配实现。[LEL 的钉钉仓库](https://github.com/Lel-Downloader/dingtalk_downloader)本次仅见说明文件 | 先确定课程平台、课程和课时。已购买、可播放、可导出分别确认。第三方课程页按实际站点归属，不能向其传递钉钉会话 |

## GitHub 项目如何取舍

以下三种地址可用作离线识别样例。示意值只表示字段位置，真实账号下的访问和保存权限还需单独验证。直播参数还可能出现在[网页片段](https://github.com/NAXG/GoDingtalk/blob/4ea84623eb0fef658346e262205eb782571cd61d/main.go#L546-L590)中，不能在识别前统一丢弃。

```text
https://n.dingtalk.com/dingding/live-room/index.html?roomId=ROOM&liveUuid=LIVE
https://shanji.dingtalk.com/app/transcribes/RECORD
https://qr.dingtalk.com/page/yunpan?route=previewDentry&spaceId=SPACE&fileId=FILE&type=file
```

| 项目 | 可借鉴的部分 | 使用限制 |
| --- | --- | --- |
| [NAXG/GoDingtalk](https://github.com/NAXG/GoDingtalk/blob/4ea84623eb0fef658346e262205eb782571cd61d/main.go#L289-L355) | 由浏览器完成直播登录，按分享链接处理单场或多场。[会话失效反馈](https://github.com/NAXG/GoDingtalk/issues/12)可作重启复验用例 | [回放处理](https://github.com/NAXG/GoDingtalk/blob/4ea84623eb0fef658346e262205eb782571cd61d/main.go#L496-L539)取得播放地址后进入下载，未见独立保存权限判定。拾流不沿用其凭据文件和地址日志 |
| [KINGSTON-115/dingtalk-replay-downloader](https://github.com/KINGSTON-115/dingtalk-replay-downloader) | MIT 浏览器扩展。可参考回放参数、HLS 分片和登录失效提示 | 依赖已登录浏览器，拾流只使用本站专用环境，下载失败不自动改成 TS 成品 |
| [ULing19/DingTalkDownloader](https://github.com/ULing19/DingTalkDownloader/blob/3a2b424efc5b17dbe840c5ca27b60eb11581d990/dingtalk_media.py#L258-L370) | 可参考群直播、闪记、群文件三类地址区分及[离线用例](https://github.com/ULing19/DingTalkDownloader/blob/3a2b424efc5b17dbe840c5ca27b60eb11581d990/tests/test_dingtalk_media.py#L243-L275) | 源码有 [MIT 许可](https://github.com/ULing19/DingTalkDownloader/blob/main/LICENSE)，[公开发行版](https://github.com/ULing19/DingTalkDownloader#readme)另有激活要求。拾流不依赖其程序 |

## 拾流接入与验收

1. 在 `Providers/DingTalk/` 内按入口分别处理链接、目录、权限和取流。用现有 `ISite`、`IAuthProvider` 与[专用 Edge](../../src/VideoDownload/Providers/IsolatedEdge.cs)，由[应用入口](../../src/VideoDownload/App.axaml.cs)注册。暂不修改 Core 和队列契约。已认领的链接解析失败、无权或取消时就地结束。
2. 沿用[账号恢复](../authentication.md)和[资源树](../resource-tree.md)。取消扫码时保留原输入，换号或切换组织后重新核对目录与已选项。任务仅保存稳定资源引用和输出意图。临时分享参数、播放地址、凭据和响应原文不进任务、历史或日志。
3. 首次只验证明确允许保存的 HTTPS 明文 HLS 点播。执行时按原资源重新取址，C# 经共享预算写入暂存，[MediaTools](../../src/VideoDownload/Infrastructure/Media/MediaTools.cs) 封装并校验本地音视频后交队列发布。受保护的媒体、整片直链和来源不明的候选均停止。来源发生变化时禁止拼接旧分段。
4. 每类至少核对一个允许保存和一个仅可观看或无权的样本，分别记录登录复验、资源解析、预检提交与实际成品。复查扫码取消、登录失效、组织切换、重启恢复、撤销权限及地址过期。只有通过真实下载和重开验证的入口才列入[站点验收表](../media-extraction/site-matrix.md)。
