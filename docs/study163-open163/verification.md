# 网易双站登录组装与 N0–N3 验收

2026-12-18 · Windows · [登录方案](login-plan.md) · [下载计划](implementation-plan.md)

## 审核登录时先看这里

1. [应用组装](../../src/VideoDownload/App.axaml.cs)注册两份独立单例 `StudyAccount` 与 `OpenAccount`。各自以同一个实例提供 `IAuthProvider` 并注入站点，避免设置页和课程请求使用不同账号。两站共用无自动 Cookie 和无自动跳转的 [HTTP 客户端](../../src/VideoDownload/Providers/NetEase/CourseHttp.cs)。只有本站课程接口显式带会话，媒体、清单和分片请求不携带账号。
2. [LoginStep](../../src/VideoDownload/Core/Contracts.cs) 增加可选的 [WebLoginPage](../../src/VideoDownload/Core/WebLoginPage.cs)，原文字和图片步骤保持可用。公共层只据此决定是否挂载浏览器。目录、输出、队列、预检、登录服务接口和工作区结构保持原样。
3. [账号弹层](../../src/VideoDownload/UI/Accounts.cs)在当前窗口内显示 [WebView2 控制器](../../src/VideoDownload/UI/LoginBrowser.cs)。[临时目录](../../src/VideoDownload/UI/LoginProfile.cs)按次隔离，使用 InPrivate。退出后尝试清理，若主进程先退出，下次打开网页登录时再回收已释放的目录。授权仅发生在本次官网窗口，不读取用户日常浏览器或 LEL 会话。
4. [会话管理](../../src/VideoDownload/Providers/NetEase/CourseAccount.cs)每次只取指定站点 URI 匹配的 Cookie，使用独立 HTTP 请求复验。网页就绪、跳转、手动复查或等待约 4 秒可触发核对，6 分钟超时。验证通过才替换当前账号。取消、超时或旧轮次迟到不能覆盖新身份。
5. [云课堂](../../src/VideoDownload/Providers/Study163/StudyAccount.cs)使用独立登录页，按首页 `window.webUser.id` 复验。[公开课](../../src/VideoDownload/Providers/Open163/OpenAccount.cs)默认打开扫码页，提供官网首页备用入口，按 `loginStatus.do` 的业务码和用户字段复验。公开课列表也带本站会话。目录缓存按账号版本隔离，授权变更后按原选中位置重建。

**保持登录的范围。** Windows 当前用户 DPAPI 分站保护 `%LOCALAPPDATA%\Shiliu\study163.session` 与 `open163.session`。持久 Cookie 按网站有效期保存，接口下发更新时重新保存，启动后复验。仅限当前会话的 Cookie 只驻留在进程内。若网站提供“十天内免登录”等选项，由用户自行决定是否启用。网页表单、手机号、密码和验证码不由拾流采集。服务端可随时使会话失效，登录与课程权益分别核对。

## 实测和回归

| 验证 | 结论 |
| --- | --- |
| 原生网页登录 | Windows 下用独立校园文献站样例验证打开、取消、重新进入和模拟授权回到设置。另用同一宿主在空白环境分别加载两站登录页，确认能够查询当前浏览环境。未提交表单或扫描登录码。 |
| 模拟身份 | 测试会话通过公开课访客拦截、登录重试、两站隔离、DPAPI 重建复验、服务端续期后再次重建、取消新登录保留旧账号、换号后重读与独立退出。 |
| 公开课访客 | `EHE4FVNHS` 定位 24 集中的 `YHE4FVNII`。标清 MP4 完整下载并校验，16,251,040 字节。 |
| 云课堂访客 | `1004987028` 解析 82 个视频，课时 `1284267257` 明文 HLS 生成 MP4 并校验，62,688,315 字节。`1003050007` 解析 4 个视频，课时 `1003469025` 预检得到三档 MP4。测试目录随验证结束清除。 |
| 离线传输 | 固定 HTTP 响应和真实 FFmpeg 样本覆盖两站混合预检、工作区重开、公开课仅有 HLS、强 ETag 续传、区间被忽略、清单变更、受保护清单拒绝、成品发布和历史重开。 |
| 覆盖边界 | 本期接普通课程和公开课分集视频，输出 MP4。仅处理支持的直链和已结束的合轨明文 TS 清单。N4 课件、字幕和 N5 已购课程入口未接入。没有改动 B 站 HLS 公共依赖，网易点播解析与断点放在本站目录。 |

## 本人账号待验步骤

从「设置 → 全部站点与账号」依次打开两站官网，按官网提示完成授权。公开课可切换手机号，独立页异常时可点「从官网首页登录」。观察自动返回、昵称及手动复查。核对以下结果。

- 用需要登录的公开课链接复验。先以访客打开，再登录，核对原分集定位、视频选项和预检，确保不自动提交。无购买权益时应保留具体限制。
- 保留两站登录，彻底退出程序并重开，确认仍在网站有效期内的身份可以继续读取目录。仅退出公开课后云课堂应继续可用。
- 取消换号、验证码过期、第三方跳转、断网、登录后仍无权、下载中失效需分别核对。若身份未恢复，仅记录站点、入口、阶段和错误分类，不提供 Cookie、验证码或授权地址。

## 复现

```powershell
dotnet build -c Release -p:CheckBoundaries=true
dotnet run --file tests/NetEase.cs
dotnet run --file tests/WebLogin.cs
dotnet run -c Release --file tests/WebLogin.cs -- --official
dotnet run --file tests/NetEasePublic.cs -- 4
dotnet run --file tests/NetEasePublic.cs -- --download 24 82
dotnet run --file tests/Protocols.cs
dotnet run --file tests/Regression.cs
dotnet run --file tests/Desktop.cs
dotnet run --file tests/PhaseC.cs
```

`WebLogin.cs` 需要 Windows、WebView2 和网络，默认加载 example.org。加 `--official` 时使用网易官网页面，身份结果仍由测试模拟。`NetEasePublic.cs` 仅用访客身份，数字指定样本课程的视频数。媒体工具默认使用 Windows 工具缓存，也可指定 `SHILIU_FFMPEG_DIR`。
